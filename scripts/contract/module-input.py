#!/usr/bin/env python3
"""Derive client operations and package the OpenAPI documents that supply them."""

import argparse
from collections import defaultdict
from copy import deepcopy
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import urllib.request


ROOT = Path(__file__).resolve().parents[2]
SOURCE_REPO = "2746267826/pim-api"
RAW = f"https://raw.githubusercontent.com/{SOURCE_REPO}"
SHA = re.compile(r"^[0-9a-f]{40}$")
METHOD = re.compile(r"\b(GET|PUT|POST|DELETE|PATCH|HEAD|OPTIONS|TRACE)\b")
REF = "#/components/"


class ContractError(ValueError):
    pass


def load(path):
    return json.loads(path.read_bytes())


def encode(value):
    return (json.dumps(value, sort_keys=True, indent=2, ensure_ascii=False) + "\n").encode()


def save(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    content = encode(value)
    if not path.is_file() or path.read_bytes().replace(b"\r\n", b"\n") != content:
        path.write_bytes(content)


def route_module(layout, path):
    matches = [name for name, prefixes in layout["modules"].items()
               if any(path == prefix or path.startswith(prefix + "/") for prefix in prefixes)]
    if len(matches) != 1 or path == layout["fallbackPath"]:
        raise ContractError(f"{path} has no unique client module")
    return matches[0]


def source_text(path):
    # Keep quoted API templates available while removing ordinary source comments.
    return re.sub(r'/\*[\s\S]*?\*/|(?m:^[ \t]*//[^\n]*)', "", path.read_text(encoding="utf-8"))


def android_operations(root):
    network = root / "src/client-android"
    lines = re.compile(r'@(?:retrofit2\.http\.)?(GET|PUT|POST|DELETE|PATCH|HEAD|OPTIONS|TRACE)'
                       r'\s*\(\s*"([^"]+)"\s*\)(?:\s*@\w+(?:\([^)]*\))?)*\s*suspend\s+fun\s+(\w+)')
    candidates = re.compile(r"@(?:retrofit2\.http\.)?(?:GET|PUT|POST|DELETE|PATCH|HEAD|OPTIONS|TRACE|HTTP)\b")
    result = []
    for file in network.rglob("*.kt"):
        if "main" not in file.relative_to(network).parts:
            continue
        text = source_text(file)
        if re.search(r"(?m)^\s*import retrofit2\.http\.\w+\s+as\b", text):
            raise ContractError(f"Use the original Retrofit annotation name in {file}")
        parsed = lines.findall(text)
        if len(parsed) != len(candidates.findall(text)):
            raise ContractError(f"Unrecognized Retrofit endpoint declaration in {file}")
        for method, path, function in parsed:
            result.append({"apiService": function, "method": method,
                           "path": path if path.startswith("/") else f"/api/v1/{path}"})
    endpoints = network / "core/src/main/java/com/pim/core/settings/PimServerEndpoints.kt"
    probe = network / "app/src/main/java/com/pim/app/status/ConnectionProbeService.kt"
    entry = re.search(r'versionUrl\s*=\s*\w+\.resolve\("([^"]+)"\)', source_text(endpoints))
    if not entry or "anonymousRequest(endpoints.versionUrl)" not in source_text(probe):
        raise ContractError("Cannot find the typed server version probe")
    result.append({"apiService": "connectionProbeVersion", "method": "GET", "path": entry[1]})
    shell = root / "src/client-shell-android/app/src/main/java/com/pim/shell/BrowserActivity.kt"
    entry = re.search(r'java\.net\.URL\("[^"\n]*(/api/client/shell/[^"\n]+)"\)', source_text(shell))
    if not entry:
        raise ContractError("Cannot find the Android shell update request")
    result.append({"apiService": "shellCheckLatest", "method": "GET", "path": entry[1]})
    entry = re.search(r'fetchStatus\("\$normalized(/[^"]+)"\)', source_text(shell.with_name("HealthChecker.kt")))
    if not entry:
        raise ContractError("Cannot find the Android shell health request")
    result.append({"apiService": "shellCheckHealth", "method": "GET", "path": entry[1], "raw": True})
    return result


def windows_operations(root):
    services = root / "src/client-windows/Pim.Client.Core/Services"
    boundary = root / "src/client-windows/Pim.Client.Core/Contract"
    catalog = {}
    for file in sorted(boundary.glob("ContractRequests*.cs")):
        for name, method, path in re.findall(
            r'internal static readonly \(string Method, string Path\) (\w+)\s*=\s*\("([A-Z]+)", "([^"]+)"\);',
            source_text(file),
        ):
            if name in catalog:
                raise ContractError(f"Duplicate typed Windows request {name}")
            catalog[name] = (method, path)
    if not catalog:
        raise ContractError("Failed to read typed Windows request declarations")
    result = []
    used_names = set()
    for file in services.glob("ApiClient*.cs"):
        source = source_text(file)
        for body in re.split(r'(?m)(?=^    (?:public|private|internal|protected)\s)', source):
            method = re.match(r'\s*public (?:async )?Task<[^;\n]+>\s+(\w+)\(', body)
            if not method:
                continue
            used = set(re.findall(r'ContractOperation\.(\w+)', body))
            if len(used) != 1 or not used <= catalog.keys():
                raise ContractError(f"{file.name}: {method[1]} must use one known HTTP operation")
            name = next(iter(used))
            if method[1] != name + "Async" or name in used_names:
                raise ContractError(f"{file.name}: request {name} must have one matching HTTP method")
            used_names.add(name)
            verb, route = catalog[name]
            result.append({"apiClient": method[1], "method": verb, "path": route})
    if unused := catalog.keys() - used_names:
        raise ContractError(f"Unused Windows request declarations: {sorted(unused)}")
    shell = root / "src/client-shell-windows/Pim.Shell.App/ShellWindow.xaml.cs"
    entry = re.search(r'GetFromJsonAsync<\w+>\(\$"[^"\n]*(/api/client/shell/[^"\n]+)"', source_text(shell))
    if not entry or not any(op["method"] == "GET" and op["path"] == entry[1] for op in result):
        raise ContractError("The Windows shell update must use the declared GET endpoint")
    entry = re.search(r'GetAsync\(new Uri\(\$"[^"\n]*(/health)"', source_text(shell.with_name("ServerHealthClient.cs")))
    if not entry:
        raise ContractError("Cannot find the Windows shell health request")
    result.append({"method": "GET", "path": entry[1], "raw": True})
    return result


def operation_files(root, layout):
    if (root / "src/client-android").is_dir():
        entries = android_operations(root)
    else:
        entries = windows_operations(root)
    groups = defaultdict(list)
    for entry in entries:
        groups[route_module(layout, entry["path"])].append(entry)
    return {key: {"schemaVersion": 1, "operations": sorted(values, key=lambda row: (
        row["path"], row["method"], row.get("apiService", row.get("apiClient", ""))))}
        for key, values in groups.items()}


def refs(value):
    if isinstance(value, dict):
        for key, child in value.items():
            if key == "$ref":
                yield value, child
            elif isinstance(child, (list, dict)):
                yield from refs(child)
    elif isinstance(value, list):
        for child in value:
            yield from refs(child)


def pointer_key(pointer):
    if not pointer.startswith(REF):
        raise ContractError(f"Unexpected component reference {pointer}")
    kind, name = pointer[len(REF):].split("/", 1)
    return kind, name.replace("~1", "/").replace("~0", "~")


def keep_components(all_components, roots):
    result = {}
    pending = set(roots)
    while pending:
        kind, name = pending.pop()
        group = result.setdefault(kind, {})
        if name in group:
            continue
        definition = all_components.get(kind, {}).get(name)
        if definition is None:
            raise ContractError(f"Missing {kind}/{name}")
        group[name] = definition
        pending.update(pointer_key(pointer) for _, pointer in refs(definition))
    return result


def select(document, shared, operations, *, bundle=True):
    view = deepcopy(document)
    shared_defs = shared.get("components", {})
    local = view.pop("components", {})
    paths = view.pop("paths")
    selected = {}
    for entry in operations["operations"]:
        path = entry["path"]
        method = entry["method"].lower()
        item = paths.get(path, {})
        if method not in item:
            raise ContractError(f"Missing upstream operation {method.upper()} {path}")
        path_item = selected.setdefault(path, {key: value for key, value in item.items()
                                               if not METHOD.fullmatch(key.upper())})
        path_item[method] = item[method]
    view["paths"] = selected
    combined = deepcopy(shared_defs)
    for kind, values in local.items():
        group = combined.setdefault(kind, {})
        for name, definition in values.items():
            if name in group:
                if kind != "securitySchemes" or definition != {"$ref": f"../shared.json#{REF[1:]}{kind}/{name}"}:
                    raise ContractError(f"Redefined shared component {kind}/{name}")
            else:
                group[name] = definition
    # Normalize the selected operations and component dependencies for generators.
    for node, pointer in refs([view, combined]):
        if pointer.startswith("../shared.json" + REF):
            node["$ref"] = pointer.removeprefix("../shared.json")
        elif not pointer.startswith(REF):
            raise ContractError(f"Unexpected external reference {pointer}")
    roots = {pointer_key(pointer) for _, pointer in refs(view)}
    for path_item in selected.values():
        for method, operation in path_item.items():
            if not METHOD.fullmatch(method.upper()):
                continue
            for requirement in operation.get("security", shared.get("security", [])):
                roots.update(("securitySchemes", name) for name in requirement)
    if security := shared.get("security"):
        view["security"] = security
    if metadata := shared.get("x-pim-transport-security"):
        view["x-pim-transport-security"] = metadata
    view["components"] = keep_components(combined, roots)
    if not bundle:
        # Keep the canonical shared set in one file in the checkout. A standalone
        # OpenAPI package is created only when the generator or validator needs it.
        view.pop("security", None)
        view.pop("x-pim-transport-security", None)
        included = view["components"]
        for kind, entries in list(included.items()):
            for name in entries.keys() & shared_defs.get(kind, {}).keys():
                del entries[name]
            if not entries:
                del included[kind]
        for kind, name in roots:
            if kind == "securitySchemes" and name in shared_defs.get(kind, {}):
                included.setdefault(kind, {})[name] = {
                    "$ref": f"../shared.json#/components/{kind}/{name}",
                }
        for node, pointer in refs(view):
            kind, name = pointer_key(pointer.removeprefix("../shared.json"))
            if name in shared_defs.get(kind, {}):
                node["$ref"] = "../shared.json" + pointer.removeprefix("../shared.json")
    return view


def compose(documents):
    result = {}
    for name, document in documents.items():
        if not result:
            result = {key: value for key, value in document.items()
                      if key not in {"paths", "components"}}
            result["paths"] = {}
            result["components"] = {}
        for field in ("openapi", "security", "servers", "x-pim-transport-security"):
            if result.get(field) != document.get(field):
                raise ContractError(f"{name}: conflicting locked OpenAPI metadata for {field}")
        for path, operation in document["paths"].items():
            if path in result["paths"]:
                raise ContractError(f"{path} belongs to multiple client modules")
            result["paths"][path] = operation
        for kind, values in document["components"].items():
            dest = result["components"].setdefault(kind, {})
            for component, definition in values.items():
                if component in dest and dest[component] != definition:
                    raise ContractError(f"{name}: conflicting locked definition for {kind}/{component}")
                dest[component] = definition
    if not result:
        raise ContractError("No client contract modules")
    return result


def fetch(ref, path, local):
    if local:
        return (local / path).read_bytes()
    if not SHA.fullmatch(ref) or not re.fullmatch(r"contract/[a-z0-9./-]+\.json", path) or ".." in path:
        raise ContractError(f"Invalid upstream identity for {path}")
    url = f"{RAW}/{ref}/{path}"
    with urllib.request.urlopen(url, timeout=30) as response:
        if response.geturl() != url:
            raise ContractError(f"Unexpected redirect for {path}")
        return response.read()


def record(ref, path, content):
    return {"commit": ref, "bytes": len(content), "sha256": hashlib.sha256(content).hexdigest(),
            "sourcePath": path, "sourceUrl": f"{RAW}/{ref}/{path}"}


def read_lock(path, source_path):
    lock = load(path)
    if lock["schemaVersion"] != 1 or not SHA.fullmatch(lock["commit"]):
        raise ContractError(f"Invalid lock version or commit for {path.name}")
    source = lock["source"]
    if source["sourcePath"] != source_path or source["commit"] != lock["commit"]:
        raise ContractError(f"Invalid source for {path.name}")
    return lock


def locked_source(lock, local):
    source = lock["source"]
    commit = source["commit"]
    path = source["sourcePath"]
    raw = fetch(commit, path, local)
    if source != record(commit, path, raw):
        raise ContractError(f"Source bytes or provenance mismatch for {path}")
    return json.loads(raw)


def tracked_shared(directory, local=None, verify=False):
    shared = load(directory / "shared.json")
    lock = read_lock(directory / "locks/shared.json", "contract/shared.json")
    if lock["snapshotSha256"] != hashlib.sha256(encode(shared)).hexdigest():
        raise ContractError("Shared snapshot hash differs from the lock")
    if verify and locked_source(lock, local) != shared:
        raise ContractError("Vendored shared contract differs from its pinned source")
    return shared


def locked_documents(directory, groups, local=None, verify=False, shared=None):
    docs = {}
    if shared is None:
        shared = tracked_shared(directory, local, verify)
    for name, operations in groups.items():
        snap = load(directory / "modules" / f"{name}.json")
        lock_path = directory / "locks" / f"{name}.json"
        lock = read_lock(lock_path, f"contract/modules/{name}.json")
        if lock["snapshotSha256"] != hashlib.sha256(encode(snap)).hexdigest():
            raise ContractError(f"{name}: snapshot hash differs from the lock")
        if verify:
            expected = select(locked_source(lock, local), shared, operations, bundle=False)
            if expected != snap:
                raise ContractError(f"{name}: vendored module differs from its pinned contract")
        docs[name] = select(snap, shared, operations)
    return docs


def assert_operation_files(directory, groups):
    actual = {file.stem: load(file) for file in directory.glob("*.json")}
    if actual != groups:
        changed = sorted(name for name in actual.keys() | groups.keys() if actual.get(name) != groups.get(name))
        raise ContractError(f"Operation lists differ from HTTP declarations: {changed}")


def current_upstream():
    import subprocess
    output = subprocess.check_output(
        ["git", "ls-remote", f"https://github.com/{SOURCE_REPO}.git", "refs/heads/master"],
        text=True, timeout=60,
    )
    ref = output.split()[0]
    if not SHA.fullmatch(ref):
        raise ContractError("Cannot resolve API master to an immutable commit")
    return ref


def refresh(directory, group_dir, layout, groups, args):
    commit = args.ref
    if not SHA.fullmatch(commit or ""):
        raise ContractError("Pass --ref with an immutable upstream commit SHA")
    chosen = set(args.module or groups)
    if chosen - groups.keys():
        raise ContractError(f"No client operations for {sorted(chosen - groups.keys())}")
    if any(lock.stem not in groups and lock.stem != "shared" for lock in (directory / "locks").glob("*.json")):
        raise ContractError("Remove the unused module's operation list, snapshot, lock and generated files together")
    source_routing = fetch(commit, "contract/routing.json", args.local_upstream)
    if json.loads(source_routing) != layout:
        raise ContractError("Upstream module routing has changed. Review contract/routing.json before updating locks.")
    shared_path = "contract/shared.json"
    shared_raw = fetch(commit, shared_path, args.local_upstream)
    shared = json.loads(shared_raw)
    new = {}
    for name in sorted(chosen):
        path = f"contract/modules/{name}.json"
        data = fetch(commit, path, args.local_upstream)
        document = select(json.loads(data), shared, groups[name], bundle=False)
        new[name] = (document, {"schemaVersion": 1, "commit": commit, "source": record(commit, path, data),
                                "snapshotSha256": hashlib.sha256(encode(document)).hexdigest()})
    documents = locked_documents(directory, {name: entry for name, entry in groups.items() if name not in chosen},
                                 shared=shared)
    documents.update({name: select(entry[0], shared, groups[name]) for name, entry in new.items()})
    compose(documents)
    shared_new = {"schemaVersion": 1, "commit": commit, "source": record(commit, shared_path, shared_raw),
                  "snapshotSha256": hashlib.sha256(encode(shared)).hexdigest()}
    shared_lock = directory / "locks/shared.json"
    if not shared_lock.is_file() or load(shared_lock).get("snapshotSha256") != shared_new["snapshotSha256"] or args.pin:
        save(directory / "shared.json", shared)
        save(shared_lock, shared_new)
    for name, (document, lock) in new.items():
        save(group_dir / f"{name}.json", groups[name])
        save(directory / "modules" / f"{name}.json", document)
        lock_path = directory / "locks" / f"{name}.json"
        previous = load(lock_path) if lock_path.is_file() else {}
        if (previous.get("snapshotSha256") != lock["snapshotSha256"]
                or "source" not in previous or args.pin):
            save(lock_path, lock)


def assemble(directory, group_dir, groups, args):
    assert_operation_files(group_dir, groups)
    for folder in ("modules", "locks"):
        names = {f.stem for f in (directory / folder).glob("*.json")}
        expected = groups.keys() | ({"shared"} if folder == "locks" else set())
        if names != expected:
            raise ContractError(f"Stale or missing {folder}: {sorted(names ^ expected)}")
    documents = locked_documents(directory, groups, args.local_upstream, args.command == "verify")
    if args.command == "verify":
        compose(documents)
        print(f"Verified {len(documents)} client locks against immutable API commits")
        return
    target = args.output
    target.mkdir(parents=True, exist_ok=True)
    aggregate = compose(documents)
    save(target / "openapi.json", aggregate)
    unique = {(entry["method"], entry["path"]): entry
              for data in groups.values() for entry in data["operations"] if not entry.get("raw")}
    save(target / "operations.json", {"schemaVersion": 1, "operations": [unique[key] for key in sorted(unique)]})


def latest(directory, groups, layout, args):
    commit = args.ref or current_upstream()
    if json.loads(fetch(commit, "contract/routing.json", args.local_upstream)) != layout:
        raise ContractError("Upstream module routing differs from the client routing map")
    shared = json.loads(fetch(commit, "contract/shared.json", args.local_upstream))
    old = locked_documents(directory, groups)
    changed = []
    for name in args.module or sorted(groups):
        if name not in groups:
            continue
        current = json.loads(fetch(commit, f"contract/modules/{name}.json", args.local_upstream))
        if old[name] != select(current, shared, groups[name]):
            changed.append(name)
    if changed:
        raise ContractError(f"Upstream changes need a refreshed lock for {', '.join(changed)}")
    print("Selected client modules match the verified API reference")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=("derive", "refresh", "verify", "assemble", "latest"))
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--local-upstream", type=Path)
    parser.add_argument("--ref")
    parser.add_argument("--module", action="append")
    parser.add_argument("--pin", action="store_true", help="Record provenance even for identical inputs")
    args = parser.parse_args()
    if args.local_upstream:
        if os.environ.get("CI") or os.environ.get("GITHUB_ACTIONS"):
            parser.error("A local upstream fixture is only available outside CI")
    directory = args.root / "contract"
    group_dir = args.root / "scripts/contract/operations"
    layout = load(directory / "routing.json")
    groups = operation_files(args.root, layout)
    if args.command == "refresh":
        refresh(directory, group_dir, layout, groups, args)
    elif args.command == "derive":
        for name, data in groups.items():
            save(group_dir / f"{name}.json", data)
    elif args.command == "latest":
        assert_operation_files(group_dir, groups)
        latest(directory, groups, layout, args)
    else:
        if args.command == "assemble" and args.output is None:
            parser.error("--output is required for assemble")
        assemble(directory, group_dir, groups, args)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, OSError, KeyError, AttributeError, TypeError) as error:
        print(f"Client module contract error: {error}", file=sys.stderr)
        sys.exit(1)
