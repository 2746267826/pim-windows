#!/usr/bin/env python3
"""Process a Windows-authored frozen version on the job-local e139 API."""

import argparse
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


def require(condition, message):
    if not condition:
        raise ValueError(message)


def exercise(api, model_url, credentials, note_id, version_id, query):
    def request(method, path, token=None, body=None):
        status, payload, headers = api.call_full(method, path, body=body, token=token)
        code = payload.get("code") if isinstance(payload, dict) else None
        correlation = next((value for key, value in headers.items()
                            if key.lower() == "x-correlation-id"), None)
        require(status == 200 and code == 0,
                f"{method} {path} HTTP {status} code={code} correlation={correlation}")
        return api.data_of(payload)

    token = request("POST", "/api/v1/auth/login", body=credentials)["accessToken"]
    model = request("POST", "/api/v1/ai/models", token, {
        "name": "e139 Windows processing", "model": "e139-windows-vision",
        "baseUrl": model_url + "/v1/", "enabled": True, "capabilities": ["Text", "Vision"],
        "timeoutSeconds": 30, "maxOutputTokens": 1024, "apiKey": uuid.uuid4().hex,
    })
    settings = request("GET", SETTINGS, token)
    request("PUT", SETTINGS, token, {
        "expectedRevision": settings["revision"], "enabled": True,
        "textModelId": model["id"], "visionModelId": model["id"],
        "noteOrganizationModelId": model["id"],
    })
    configured = request("GET", SETTINGS, token)
    require(configured["enabled"] and configured["visionModelId"] == model["id"]
            and configured["noteOrganizationModelId"] == model["id"],
            "The isolated photo organization model is not enabled")
    state_path = f"{PROCESSING}?noteId={note_id}&versionId={version_id}"
    current_path = f"/api/v1/native-notes/{note_id}/current"
    current = request("GET", current_path, token)
    snapshot = json.loads(current["inputJson"])["note"]
    require(current["upload"]["versionId"] == version_id,
            "Processing target is not the uploaded Windows version")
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
    require(api.clock_snapshot(token, note_id, query) == before,
            "Processing acceptance changed the source clocks")

    deadline = time.monotonic() + 95
    while True:
        completed = request("GET", state_path, token)
        if completed["state"] in ("Completed", "NeedsAttention") or time.monotonic() >= deadline:
            break
        time.sleep(2)
    require(completed["state"] == "Completed",
            f"Processing ended at {completed['state']}")
    by_id = request("GET", f"{PROCESSING}/{processing_id}", token)
    require(by_id["processingId"] == completed["processingId"] == processing_id
            and by_id["noteId"] == note_id and by_id["versionId"] == version_id
            and by_id["state"] == "Completed"
            and by_id["derived"]["taskId"] == derived_id
            and by_id["derived"]["state"] == "Succeeded"
            and by_id["asr"]["state"] == "NotApplicable",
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
    return {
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


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--api-dir", type=Path, required=True)
    parser.add_argument("--api-base", required=True)
    parser.add_argument("--credentials", type=Path, required=True)
    parser.add_argument("--model-port", required=True)
    parser.add_argument("--note-id", type=uuid.UUID, required=True)
    parser.add_argument("--version-id", type=uuid.UUID, required=True)
    parser.add_argument("--query", required=True)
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
                                str(args.version_id), args.query)
            print("[E139-PROCESSING] " + json.dumps(evidence, ensure_ascii=False), flush=True)
        finally:
            if model.poll() is None:
                model.terminate()


if __name__ == "__main__":
    main()
