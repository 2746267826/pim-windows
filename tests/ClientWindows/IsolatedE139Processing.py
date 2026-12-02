#!/usr/bin/env python3
"""Process a Windows-authored frozen version on the job-local e139 API."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import time
from urllib.error import URLError
from urllib.parse import urlsplit
from urllib.request import urlopen
import uuid

from IsolatedE139Trio import load_acceptance


PROCESSING = "/api/v1/native-notes/processing"
SETTINGS = "/api/v1/ai/model-settings"
ROUTING = "/api/v1/native-notes/asr-routing/config"
ASR_TASKS = "/api/v1/native-notes/asr-tasks"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def compact(value):
    return json.dumps(value, ensure_ascii=False, separators=(",", ":"))


def try_url(url):
    try:
        with urlopen(url, timeout=5) as response:
            raw = response.read()
            return {"status": response.status,
                    "body": json.loads(raw) if raw else None}
    except Exception as error:  # diagnostic payload must never mask the original failure
        return {"exception": f"{type(error).__name__}: {error}"}


def exercise(api, model_url, credentials, note_id, version_id, query, recording_id=None):
    def request(method, path, token=None, body=None):
        status, payload, headers = api.call_full(method, path, body=body, token=token)
        code = payload.get("code") if isinstance(payload, dict) else None
        correlation = next((value for key, value in headers.items()
                            if key.lower() == "x-correlation-id"), None)
        require(status == 200 and code == 0,
                f"{method} {path} HTTP {status} code={code} correlation={correlation}")
        return api.data_of(payload)

    def try_request(method, path, token=None, body=None):
        try:
            status, payload, _ = api.call_full(method, path, body=body, token=token)
            code = payload.get("code") if isinstance(payload, dict) else None
            return {"status": status, "code": code, "body": payload}
        except Exception as error:  # diagnostic payload must never mask the original failure
            return {"exception": f"{type(error).__name__}: {error}"}

    token = request("POST", "/api/v1/auth/login", body=credentials)["accessToken"]
    model = request("POST", "/api/v1/ai/models", token, {
        "name": "e139 Windows processing", "model": "e139-windows-vision",
        "baseUrl": model_url + "/v1/", "enabled": True, "capabilities": ["Text", "Vision"],
        "timeoutSeconds": 30, "maxOutputTokens": 1024, "apiKey": uuid.uuid4().hex,
    })
    settings = {
        "expectedRevision": request("GET", SETTINGS, token)["revision"], "enabled": True,
        "textModelId": model["id"], "visionModelId": model["id"],
        "noteOrganizationModelId": model["id"],
    }
    if recording_id is not None:
        asr = request("POST", "/api/v1/ai/models", token, {
            "name": "e139 Windows transcription", "model": "mimo-v2.5-asr",
            "baseUrl": model_url + "/v1/", "enabled": True, "capabilities": ["Transcription"],
            "asrPresetId": "mimo-asr", "timeoutSeconds": 30, "maxOutputTokens": 1024,
            "apiKey": uuid.uuid4().hex,
        })
        settings["transcriptionModelId"] = asr["id"]
    request("PUT", SETTINGS, token, settings)
    configured = request("GET", SETTINGS, token)
    require(configured["enabled"] and configured["visionModelId"] == model["id"]
            and configured["noteOrganizationModelId"] == model["id"],
            "The isolated organization model is not enabled")
    if recording_id is not None:
        require(configured["transcriptionModelId"] == asr["id"],
                "The isolated transcription model is not enabled")
        request("PUT", ROUTING, token, {
            "expectedRevision": request("GET", ROUTING, token)["revision"],
            "defaultRoute": "cloud-asr", "cloudModelId": asr["id"],
            "consentVersion": "e139-windows-loopback",
        })
    state_path = f"{PROCESSING}?noteId={note_id}&versionId={version_id}"
    current_path = f"/api/v1/native-notes/{note_id}/current"
    current = request("GET", current_path, token)
    payload = json.loads(current["inputJson"])
    snapshot = payload["note"]
    require(current["upload"]["versionId"] == version_id,
            "Processing target is not the uploaded Windows version")
    if recording_id is not None:
        require([item["id"] for item in payload["recordings"]] == [recording_id],
                "The uploaded source does not contain the recorded WPF material")
        transcript_query = "真实浏览器核对"
        status, transcript_hit = api.search_row_for(token, transcript_query, note_id)
        require(status == 200 and transcript_hit is None, "The unprocessed note already matches the transcript")
    before = api.clock_snapshot(token, note_id, query)
    require(api.check_clock("Windows source before processing", before,
                            snapshot["updatedAtMillis"], snapshot["createdAtMillis"]),
            "Windows source has unexpected clocks before processing")
    require(request("GET", state_path, token)["state"] == "PendingProcessing",
            "Windows source must start unprocessed")

    accepted = request("POST", PROCESSING + "/start", token,
                       {"noteId": note_id, "versionId": version_id})
    processing_id = accepted["processingId"]
    derived_id = accepted["derived"]["taskId"]
    require(bool(processing_id and derived_id)
            and accepted["noteId"] == note_id and accepted["versionId"] == version_id,
            "Accepted processing receipt has the wrong source identity")
    print("[E139-PROCESSING-ACCEPTED] " + compact(accepted), flush=True)
    require(api.clock_snapshot(token, note_id, query) == before,
            "Processing acceptance changed the source clocks")

    # ASR and organization are dispatched separately on minute boundaries.
    # Organization may first see an unfinished ASR task and run on the next tick.
    started = time.monotonic()
    deadline = started + 180
    previous = None
    while True:
        completed = request("GET", state_path, token)
        state = (completed["state"], completed["asr"]["state"], completed["derived"]["state"])
        elapsed = time.monotonic() - started
        if state != previous:
            print(f"[E139-PROCESSING-STATE] {elapsed:.1f}s {processing_id} "
                  f"overall={state[0]} asr={state[1]} organization={state[2]}", flush=True)
            print(f"[E139-PROCESSING-STATE-JSON] {elapsed:.1f}s "
                  + compact(completed), flush=True)
            previous = state
        if state[0] in ("Completed", "NeedsAttention") or time.monotonic() >= deadline:
            break
        time.sleep(2)
    if completed["state"] != "Completed":
        diagnostic = {
            "elapsedSeconds": round(elapsed, 1),
            "processingId": processing_id,
            "accepted": accepted,
            "processingState": completed,
        }
        asr_task_id = accepted.get("asr", {}).get("taskId")
        if asr_task_id:
            asr_task = try_request("GET", f"{ASR_TASKS}/{asr_task_id}", token)
            diagnostic["asrTask"] = asr_task
            diagnostic["asrSegments"] = try_request(
                "GET", f"{ASR_TASKS}/{asr_task_id}/segments?offset=0&limit=50", token)
            diagnostic["aiRequests"] = try_request(
                "GET",
                "/api/v1/ai/requests?sourceObjectType=native-note-asr-task"
                f"&sourceObjectId={asr_task_id}&page=1&pageSize=20",
                token)
        diagnostic["processingById"] = try_request("GET", f"{PROCESSING}/{processing_id}", token)
        diagnostic["modelHealth"] = try_url(model_url + "/health")
        diagnostic["modelCalls"] = try_url(model_url + "/__calls")
        print("[E139-PROCESSING-FAILURE] " + compact(diagnostic), flush=True)
        attempt_errors = []
        for source in (diagnostic.get("asrTask"), diagnostic.get("processingById")):
            body = (source or {}).get("body") or {}
            data = body.get("data") if isinstance(body, dict) else None
            attempts = (data or {}).get("attempts") or []
            attempt_errors.extend(
                f"{attempt.get('status')}:{attempt.get('errorMessage') or ''}"
                for attempt in attempts
                if attempt.get("status") not in (None, "Queued", "Running", "Succeeded"))
        require(False,
                f"Processing {processing_id} ended after {elapsed:.1f}s with "
                f"overall={state[0]} asr={state[1]} organization={state[2]}; "
                f"issueCodes={[issue['code'] for issue in completed.get('issues', [])]}; "
                f"attemptErrors={attempt_errors}; diagnostic=[E139-PROCESSING-FAILURE]")
    by_id = request("GET", f"{PROCESSING}/{processing_id}", token)
    require(by_id["processingId"] == completed["processingId"] == processing_id
            and by_id["noteId"] == note_id and by_id["versionId"] == version_id
            and by_id["state"] == "Completed"
            and by_id["derived"]["taskId"] == derived_id
            and by_id["derived"]["state"] == "Succeeded",
            "Completed organization receipt differs from the accepted task")
    require(not api.same_instant(by_id["updatedAt"], snapshot["updatedAtMillis"]),
            "Organization must record its own task clock")
    after = api.clock_snapshot(token, note_id, query)
    require(after == before, "Organization changed a list or search clock")
    persisted = request("GET", current_path, token)
    require(persisted["upload"]["versionId"] == version_id
            and persisted["inputJson"] == current["inputJson"]
            and persisted["manifestJson"] == current["manifestJson"],
            "Organization changed the frozen source")
    result = {
        "noteId": note_id,
        "versionId": version_id,
        "processingId": processing_id,
        "organizationTaskId": derived_id,
        "state": by_id["state"],
        "organizationState": by_id["derived"]["state"],
        "completedAt": by_id["updatedAt"],
        "createdAt": after["search"]["createdAt"],
        "lastEditedAt": after["search"]["updatedAt"],
        "readback": after["list"],
    }
    model_health = try_url(model_url + "/health")
    model_calls = try_url(model_url + "/__calls")
    call_rows = model_calls.get("body") if isinstance(model_calls.get("body"), list) else []
    call_counts = {}
    for call in call_rows:
        kind = call.get("kind") if isinstance(call, dict) else None
        call_counts[kind] = call_counts.get(kind, 0) + 1
    result["accepted"] = accepted
    result["model"] = {
        "health": model_health.get("body"),
        "callCounts": call_counts,
        "recentCalls": call_rows[-10:],
    }
    if recording_id is None:
        require(by_id["asr"]["state"] == "NotApplicable", "The photo must not trigger transcription")
        return result

    task_id = by_id["asr"]["taskId"]
    require(bool(task_id) and task_id == accepted["asr"]["taskId"]
            and by_id["asr"]["state"] == "Succeeded" and by_id["asr"]["hasResult"],
            "Completed transcription did not use the task accepted for the Windows recording")
    task_path = f"{ASR_TASKS}/{task_id}"
    task = request("GET", task_path, token)
    require(task["taskId"] == task_id and task["noteId"] == note_id and task["versionId"] == version_id
            and task["phase"] == "Succeeded" and task["totalSamples"] == task["completedSamples"] > 0
            and not api.same_instant(task["updatedAt"], snapshot["updatedAtMillis"]),
            "The transcription task lacks its own completion time or source identity")
    segments = request("GET", f"{task_path}/segments?offset=0&limit=20", token)
    hit_segments = [segment for segment in segments["items"]
                    if segment["status"] == "Succeeded" and transcript_query in (segment.get("transcript") or "")]
    require(hit_segments, "The expected term did not come from a successful transcription segment")
    status, hit = api.search_row_for(token, transcript_query, note_id)
    locations = (hit or {}).get("fieldLocations") or []
    require(status == 200 and hit is not None
            and any(location["field"] == "transcript" for location in locations)
            and api.same_instant(hit["createdAt"], snapshot["createdAtMillis"])
            and api.same_instant(hit["updatedAt"], snapshot["updatedAtMillis"]),
            "The successful transcription is missing from search or changed the note's clocks")
    result.update(
        recordingId=recording_id,
        transcriptionTaskId=task_id,
        transcriptionState=by_id["asr"]["state"],
        transcriptionCompletedAt=task["updatedAt"],
        transcriptionTask=task,
        transcriptionSegments=segments,
        transcriptSource={
            "segmentIndex": hit_segments[0]["index"],
            "sha256": hashlib.sha256(hit_segments[0]["transcript"].encode("utf-8")).hexdigest(),
            "fieldLocations": locations,
        },
    )
    return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--api-dir", type=Path, required=True)
    parser.add_argument("--api-base", required=True)
    parser.add_argument("--credentials", type=Path, required=True)
    parser.add_argument("--model-port", required=True)
    parser.add_argument("--note-id", type=uuid.UUID, required=True)
    parser.add_argument("--version-id", type=uuid.UUID, required=True)
    parser.add_argument("--query", required=True)
    parser.add_argument("--recording-id", type=uuid.UUID)
    args = parser.parse_args()

    require(urlsplit(args.api_base).hostname == "127.0.0.1", "The API must be job-local")
    os.environ["ACCEPTANCE_BASE"] = args.api_base
    api = load_acceptance(args.api_dir / "api-acceptance.py")
    credentials = json.loads(args.credentials.read_text(encoding="utf-8"))["jia"]
    model_url = f"http://127.0.0.1:{args.model_port}"
    with subprocess.Popen(
        ["node", str(args.api_dir / "fake-ai-server.mjs")],
        env={**os.environ, "FAKE_AI_PORT": args.model_port, "FAKE_AI_LOG": ""},
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    ) as model:
        try:
            for _ in range(50):
                require(model.poll() is None, "Loopback model exited")
                try:
                    with urlopen(model_url + "/health", timeout=2) as response:
                        if json.load(response)["status"] == "ok":
                            break
                except (URLError, TimeoutError):
                    time.sleep(0.2)
            else:
                raise ValueError("Loopback model did not become ready")
            evidence = exercise(api, model_url, credentials, str(args.note_id),
                                str(args.version_id), args.query,
                                str(args.recording_id) if args.recording_id is not None else None)
            print("[E139-PROCESSING] " + json.dumps(evidence, ensure_ascii=False), flush=True)
        finally:
            if model.poll() is None:
                model.terminate()


if __name__ == "__main__":
    main()
