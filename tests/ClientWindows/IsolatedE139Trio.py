#!/usr/bin/env python3
"""Windows #70 同作业 e139 混排三篇夹具。

在 seed-only 建好的甲乙账号之后，复用固定验收脚本（同一提交）的
``upload_note_version`` / ``list_notes`` / ``search_notes`` 辅助方法，向本轮
临时库追加三篇同词笔记，并读回列表、搜索两种排序与 ``/current``。

甲三是同内容新版本（重包），包根取 9-20、内容编辑时钟保持 9-12；真正的
「同一冻结版本再次补传」属于上传路径用例（真实分片 PUT / complete），不在本夹具。

只使用本轮 runner 临时目录里的凭据；输出只含脱敏身份、HTTP 状态与时间值，
失败诊断只记状态码和受控错误码，不回显 token 响应或进程输出。
"""

import argparse
import importlib.util
import json
import os
import sys
import uuid


def load_acceptance(path):
    spec = importlib.util.spec_from_file_location("pim_api_acceptance", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def trio_ids(rows, wanted):
    return [row.get("id") or row.get("noteId") for row in rows or []
            if (row.get("id") or row.get("noteId")) in wanted]


def diagnostic_code(payload):
    """只取受控诊断码；不输出响应正文（登录响应含会话令牌）。"""
    if isinstance(payload, dict):
        for key in ("code", "errorCode", "status"):
            value = payload.get(key)
            if value not in (None, ""):
                return str(value)
    return "-"


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--acceptance-script", required=True)
    parser.add_argument("--api-base", required=True)
    parser.add_argument("--credentials", required=True)
    parser.add_argument("--output", required=True)
    args = parser.parse_args()

    os.environ["ACCEPTANCE_BASE"] = args.api_base
    acc = load_acceptance(args.acceptance_script)
    acc.BASE = args.api_base.rstrip("/")

    with open(args.credentials, "r", encoding="utf-8") as handle:
        jia = (json.load(handle) or {}).get("jia") or {}
    status, payload = acc.call(
        "POST", "/api/v1/auth/login",
        body={"username": jia.get("username"), "password": jia.get("password")})
    token = (acc.data_of(payload) or {}).get("accessToken")
    if status != 200 or not token:
        print(f"[E139] 甲登录失败 status={status} code={diagnostic_code(payload)}")
        return 1
    print(f"[E139] 甲登录成功 status={status}")

    specs = [
        ("jia1", "甲一", acc.utc_ms(2026, 9, 1), acc.utc_ms(2026, 9, 18),
         acc.utc_ms(2026, 9, 18)),
        ("jia2", "甲二", acc.utc_ms(2026, 9, 14), None, acc.utc_ms(2026, 9, 14)),
        ("jia3", "甲三", acc.utc_ms(2026, 9, 5), acc.utc_ms(2026, 9, 12),
         acc.utc_ms(2026, 9, 12)),
    ]
    notes = {}
    for key, title, created, edited, root in specs:
        note_id = uuid.uuid4()
        note = {
            "schemaVersion": 1, "id": str(note_id), "revision": 1,
            "title": f"混排·{title}", "createdAtMillis": created,
            "blocks": [{"id": str(uuid.uuid4()), "kind": "markdown",
                        "text": f"混排词 {title}"}],
        }
        if edited is not None:
            note["updatedAtMillis"] = edited
        status, payload, failed = acc.upload_note_version(
            token, note_id, note, [], 1, root)
        version_id = (acc.data_of(payload) or {}).get("versionId") if status == 200 else None
        notes[key] = {
            "title": note["title"], "noteId": str(note_id), "versionId": version_id,
            "createdMillis": created, "editedMillis": edited, "blockId": note["blocks"][0]["id"],
        }
        print(f"[E139] 创建 {note['title']} status={status} failed={failed} "
              f"version={version_id}")
        if status != 200 or not version_id:
            print(f"[E139] 创建失败 key={key} status={status} failed={failed} "
                  f"code={diagnostic_code(payload)}")
            return 1

    # 同内容新版本（重包）：包根 9-20，note.updatedAtMillis 仍是 9-12；
    # 用它验证「仅补传/重包不推进内容编辑时钟」，而不是复用同一冻结版本字节。
    latest = notes["jia3"]
    repackaged = {
        "schemaVersion": 1, "id": latest["noteId"], "revision": 2,
        "title": latest["title"], "createdAtMillis": latest["createdMillis"],
        "updatedAtMillis": latest["editedMillis"],
        "blocks": [{"id": latest["blockId"], "kind": "markdown", "text": "混排词 甲三"}],
    }
    status, payload, failed = acc.upload_note_version(
        token, uuid.UUID(latest["noteId"]), repackaged, [], 2,
        acc.utc_ms(2026, 9, 20), base_version_id=latest["versionId"])
    repackage_id = (acc.data_of(payload) or {}).get("versionId") if status == 200 else None
    notes["jia3"]["repackageVersionId"] = repackage_id
    print(f"[E139] 甲三重包同内容新版本（revision=2，包根 9-20） status={status} "
          f"version={repackage_id}")
    if status != 200 or not repackage_id:
        print(f"[E139] 甲三重包失败 status={status} failed={failed} "
              f"code={diagnostic_code(payload)}")
        return 1

    wanted = {note["noteId"] for note in notes.values()}
    expected_edited = [notes["jia1"]["noteId"], notes["jia2"]["noteId"], notes["jia3"]["noteId"]]
    expected_created = [notes["jia2"]["noteId"], notes["jia3"]["noteId"], notes["jia1"]["noteId"]]

    list_reads = {}
    for sort, expected in (("recent_edited", expected_edited),
                           ("recent_created", expected_created)):
        status, page = acc.list_notes(token, limit=50, sort=sort)
        order = trio_ids(page.get("items"), wanted)
        list_reads[sort] = {
            "status": status, "order": order, "expected": expected,
            "matchesExpected": status == 200 and order == expected,
        }
        print(f"[E139] 列表 sort={sort} status={status} order={order} "
              f"matches={list_reads[sort]['matchesExpected']}")

    search_reads = {}
    for sort, expected in (("recent_edited", expected_edited),
                           ("recent_created", expected_created)):
        status, result, _ = acc.search_notes(token, "混排词", sort=sort, page_size=50)
        order = trio_ids(result.get("items"), wanted)
        search_reads[sort] = {
            "status": status, "order": order, "expected": expected,
            "matchesExpected": status == 200 and order == expected,
        }
        print(f"[E139] 搜索 sort={sort} status={status} order={order} "
              f"matches={search_reads[sort]['matchesExpected']}")

    # 甲二：搜索行编辑时间必须仍是 null；排序键前两段按创建瞬间回落，
    # 用固定脚本的 same_instant 比较，避免把 ISO 写法当成不同时间。
    edited_status, edited_result, _ = acc.search_notes(token, "混排词", sort="recent_edited")
    jia2_row = next((item for item in edited_result.get("items") or []
                     if item.get("id") == notes["jia2"]["noteId"]), None) or {}
    sort_key = str(jia2_row.get("sortKey") or "")
    sort_parts = sort_key.split("|")
    unknown = {
        "noteId": notes["jia2"]["noteId"],
        "updatedAtIsNull": (edited_status == 200 and bool(jia2_row)
                            and jia2_row.get("updatedAt") is None),
        "createdAt": jia2_row.get("createdAt"),
        "sortKey": sort_key,
        "sortKeyFallsBackToCreated": (
            len(sort_parts) >= 2
            and all(acc.same_instant(part, notes["jia2"]["createdMillis"])
                    for part in sort_parts[:2])),
    }
    print(f"[E139] 甲二搜索行 updatedAtIsNull={unknown['updatedAtIsNull']} "
          f"sortKey={sort_key} createdFallback={unknown['sortKeyFallsBackToCreated']}")

    # 重开读回：再读一次列表与搜索，未知不得被排序回落值写回。
    reopen_status, reopen_page = acc.list_notes(token, limit=50, sort="recent_edited")
    reopen_row = next((row for row in reopen_page.get("items") or []
                       if row.get("noteId") == notes["jia2"]["noteId"]), None) or {}
    reopen_search_status, reopen_search, _ = acc.search_notes(
        token, "混排词", sort="recent_edited")
    reopen_search_row = next((item for item in reopen_search.get("items") or []
                              if item.get("id") == notes["jia2"]["noteId"]), None) or {}
    unknown["reopenListIsNull"] = (reopen_status == 200 and bool(reopen_row)
                                   and reopen_row.get("lastModifiedAt") is None)
    unknown["reopenSearchIsNull"] = (reopen_search_status == 200 and bool(reopen_search_row)
                                     and reopen_search_row.get("updatedAt") is None)
    unknown["reopenStatus"] = reopen_status
    unknown["reopenSearchStatus"] = reopen_search_status
    print(f"[E139] 重开读回 listNull={unknown['reopenListIsNull']} "
          f"searchNull={unknown['reopenSearchIsNull']}")

    def list_page(offset, limit, sort):
        status, payload, _ = acc.call_full(
            "GET",
            f"/api/v1/native-notes?offset={offset}&limit={limit}&sort={sort}",
            token=token)
        data = acc.data_of(payload) or {}
        rows = data.get("items") or []
        return {"request": f"offset={offset}&limit={limit}&sort={sort}",
                "status": status,
                "order": trio_ids(rows, wanted),
                "allIds": [row.get("noteId") for row in rows],
                "total": data.get("total")}

    def search_page(page, page_size, sort):
        status, data, _ = acc.search_notes(
            token, "混排词", sort=sort, page=page, page_size=page_size)
        rows = data.get("items") or []
        return {"request": f"page={page}&pageSize={page_size}&sort={sort}",
                "status": status,
                "order": trio_ids(rows, wanted),
                "allIds": [item.get("id") for item in rows],
                "total": data.get("totalCount")}

    def sweep_list(sort):
        pages, offset = [], 0
        while True:
            page = list_page(offset, 2, sort)
            pages.append(page)
            offset += 2
            if page["status"] != 200 or page["total"] is None or offset >= page["total"]:
                break
        return pages

    edited_pages = sweep_list("recent_edited")
    created_pages = sweep_list("recent_created")
    edited_full_status, edited_full_page = acc.list_notes(token, limit=50, sort="recent_edited")
    created_full_status, created_full_page = acc.list_notes(
        token, limit=50, sort="recent_created")
    edited_full = [row.get("noteId") for row in edited_full_page.get("items") or []]
    created_full = [row.get("noteId") for row in created_full_page.get("items") or []]
    edited_merged = [note_id for page in edited_pages for note_id in page["allIds"]]
    created_merged = [note_id for page in created_pages for note_id in page["allIds"]]
    edited_trio = [note_id for note_id in edited_merged if note_id in wanted]
    created_trio = [note_id for note_id in created_merged if note_id in wanted]

    search_pages = [
        search_page(1, 2, "recent_edited"), search_page(2, 2, "recent_edited"),
        search_page(1, 2, "recent_created"), search_page(2, 2, "recent_created"),
    ]
    search_edited = [note_id for page in search_pages[:2] for note_id in page["allIds"]]
    search_created = [note_id for page in search_pages[2:] for note_id in page["allIds"]]

    paging = {
        "listPages": edited_pages + created_pages,
        "searchPages": search_pages,
        "listOrderMatches": (
            all(page["status"] == 200 for page in edited_pages + created_pages)
            and edited_trio == expected_edited and created_trio == expected_created),
        "searchOrderMatches": (
            all(page["status"] == 200 for page in search_pages)
            and search_edited == expected_edited and search_created == expected_created),
        "listMatchesFullOrder": (
            edited_full_status == 200 and created_full_status == 200
            and edited_merged == edited_full and created_merged == created_full),
        "listPageOfNote": {
            note_id: next(
                (index + 1 for index, page in enumerate(edited_pages)
                 if note_id in page["allIds"]), None)
            for note_id in expected_edited
        },
    }
    print(f"[E139] 列表分页合并（编辑/创建）={paging['listOrderMatches']} "
          f"整表一致={paging['listMatchesFullOrder']} "
          f"页码={paging['listPageOfNote']}")
    print(f"[E139] 搜索分页合并（编辑/创建）={paging['searchOrderMatches']}")

    current = {}
    for key, note in notes.items():
        status, payload = acc.call(
            "GET", f"/api/v1/native-notes/{note['noteId']}/current", token=token)
        upload = (acc.data_of(payload) or {}).get("upload") or {}
        current[key] = {
            "status": status, "noteId": upload.get("noteId"),
            "versionId": upload.get("versionId"), "isCurrent": upload.get("isCurrent"),
        }
        print(f"[E139] /current {note['title']} status={status} "
              f"version={upload.get('versionId')} isCurrent={upload.get('isCurrent')}")

    payload_out = {
        "query": "混排词",
        "notes": notes,
        "list": list_reads,
        "search": search_reads,
        "unknown": unknown,
        "current": current,
        "paging": paging,
    }
    with open(args.output, "w", encoding="utf-8") as handle:
        json.dump(payload_out, handle, ensure_ascii=False, indent=2)
    print(f"[E139] 清单：{args.output}（不含凭据）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
