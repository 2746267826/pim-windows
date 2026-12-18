#!/usr/bin/env python3
"""Open or update an isolated client contract PR from the current API branch."""

import argparse
from datetime import datetime
import json
import os
from pathlib import Path
import subprocess
import tempfile
from zoneinfo import ZoneInfo


BRANCH_PREFIX = "contract-sync-linux/modules-"


def run(*command, output=False):
    return subprocess.run(command, check=True, text=True, stdout=subprocess.PIPE if output else None).stdout


def read_json(*command):
    return json.loads(run(*command, output=True))


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--event-ref", default="")
    args = cli.parse_args()
    repo = os.environ["GITHUB_REPOSITORY"]
    # If a notification arrives late, evaluate the current master once. Provenance
    # records that immutable commit and the refresh never fetches a moving ref.
    ref = run("git", "ls-remote", "https://github.com/2746267826/pim-api.git",
              "refs/heads/master", output=True).split()[0]
    work_order = os.environ.get(
        "PIM_SYNC_WORK_ORDER", f"WO-{datetime.now(ZoneInfo('Asia/Shanghai')):%Y%m%d}-99",
    )
    if args.event_ref and args.event_ref != ref:
        print(f"Reconciling notification {args.event_ref} with current API {ref}")
    run("git", "fetch", "origin", "refs/heads/master:refs/remotes/origin/master")
    open_prs = read_json("gh", "pr", "list", "--repo", repo, "--state", "open", "--limit", "200",
                        "--json", "number,author,headRefName")
    open_prs = [pr for pr in open_prs if pr["headRefName"].startswith(BRANCH_PREFIX)]
    if len(open_prs) > 1:
        raise SystemExit("More than one module refresh PR is open")
    if open_prs and open_prs[0]["author"]["login"] not in {"pim-contract-sync", "pim-contract-sync[bot]"}:
        raise SystemExit("The module refresh branch belongs to a maintainer")
    branch = open_prs[0]["headRefName"] if open_prs else BRANCH_PREFIX + ref[:12]
    if open_prs:
        run("git", "fetch", "origin", branch)
        history = run("git", "log", "origin/master..FETCH_HEAD", "--format=%ae", output=True).splitlines()
        if any("pim-contract-sync" not in author or not author.endswith("@users.noreply.github.com")
               for author in history):
            raise SystemExit("The module refresh branch contains maintainer commits")
        run("git", "checkout", "-B", branch, "FETCH_HEAD")
        run("git", "merge", "--no-edit", "origin/master")
    else:
        run("git", "checkout", "-B", branch, "origin/master")
    run("python3", "scripts/contract/module-input.py", "refresh", "--ref", ref)
    run("python3", "scripts/contract/module-codegen.py", "update")
    run("python3", "scripts/contract/module-input.py", "verify")
    run("python3", "scripts/contract/module-codegen.py", "check")
    generated = ("src/client-android/core/src/main/java/com/pim/core/contract"
                 if repo.endswith("/pim-android") else "src/client-windows/Pim.Client.Core/Contract")
    run("git", "add", "--", "contract/modules", "contract/shared.json", "contract/locks",
        "scripts/contract/operations", generated)
    changed = run("git", "diff", "--cached", "--name-only", output=True).splitlines()
    if not changed:
        print("Client operation inputs already use these module contents")
        return
    title = f"chore(contract): 刷新模块契约 / refresh module contracts ({work_order})"
    run("git", "commit", "-m", title)
    # A newer update or any manual push to the same branch causes a normal
    # fast-forward push rejection, preserving the remote branch contents.
    run("git", "push", "origin", f"HEAD:refs/heads/{branch}")
    files = run("git", "diff", "--name-only", "origin/master...HEAD", output=True).splitlines()
    modules = sorted({Path(file).stem for file in files if file.startswith("contract/locks/")})
    labels = [item for module in modules for item in ("--add-label", f"contract:{module}")]
    if open_prs:
        run("gh", "pr", "edit", str(open_prs[0]["number"]), "--repo", repo, *labels)
        return
    with tempfile.TemporaryDirectory() as temp:
        body = Path(temp) / "body.md"
        body.write_text(
            f"## 概述 / Overview\n\n{work_order}\n\n"
            "## 技术修改 / Technical changes\n\n"
            f"刷新锁定模块和生成物。 Refresh locked modules and generated types from `{ref}`.\n\n"
            "## 功能变化 / Feature changes\n\n无 / None\n\n"
            "## 如何体验 / How to try it\n\n使用现有客户端操作。 Use the existing client flows.\n\n"
            "## 测试 / Tests\n\n模块锁和生成物校验通过。 Module locks and generated types verified.\n\n"
            "## 需求与验收映射 / Requirement & Acceptance Mapping\n\n"
            "| 编号 | 实现（文件/函数） | 验证方式 | 结果 | 证据 |\n"
            "|---|---|---|---|---|\n"
            f"| {work_order} | module locks | verify and codegen check | PASS | API `{ref}` |\n",
            encoding="utf-8",
        )
        labels = [item for module in modules for item in ("--label", f"contract:{module}")]
        run("gh", "pr", "create", "--repo", repo, "--base", "master", "--head", branch,
            "--title", title, "--body-file", str(body), *labels)


if __name__ == "__main__":
    main()
