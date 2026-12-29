#!/usr/bin/env python3
"""从契约快照生成 C# DTO 与 operation 定义（System.Text.Json）。

用法：
    python3 scripts/contract/generate-csharp.py --out-dir <目录> [--mapping]

产出两个文件（相对 out-dir）：
    src/client-windows/Pim.Client.Core/Contract/ContractModels.cs
    src/client-windows/Pim.Client.Core/Contract/ContractOperations.cs

设计目标（工单「pim-windows 接口边界契约化」/ issue #14）：
  * 只生成 `scripts/contract/client-operations.json` 里声明的 operation 的 schema 闭包 ——
    没声明进清单的 schema 不会进仓；声明了契约里不存在的 METHOD/path 会让生成**直接失败**，
    而不是产出半张契约。
  * 生成规则全部机械化、无手工例外，因此「手写模型对不上契约」这种偏差在生成阶段就暴露。
  * 结果只依赖 `contract/openapi.json` 与 operation 清单的字节（无时间戳、无随机顺序、
    无环境依赖），可以在 CI 里离线重跑并与仓内产物逐字节比对。

工具选型（工单要求「离线可跑、结果确定」）：本生成器只用 python3 标准库。
同仓族的 pim-android 用的是同构的自写生成器（scripts/contract/generate-kotlin.py），
两仓保持同一套语义与同一套门禁形状，便于跨仓维护。
实测 NSwag（14.7.1）在本仓不可用的原因是它无法只生成「用到的 operation」：
`nswag openapi2csclient` 会把契约全部 566 个 schema / 314 个 operation 都展开
（2,953,861 字节 / 560 个 DTO 类 / 607 个方法，实测于 contract/openapi.json@88a9d300），
且会在客户端侧引入 Newtonsoft.Json 依赖、文件头写死工具链版本。

字段可空性规则（与 OpenAPI 3.0 语义一致，不做任何「为了编过」的放宽）：
  * `required` 且不属于「请求方向的 readOnly」→ C# `required` 成员：调用方必须显式给值，
    少写一个必填字段是**编译错误**（CS9035），序列化时一定上线。
  * 其余属性 → 可空引用类型（值类型保持非空，缺字段取默认值，与契约「可缺席」一致）。
  * 契约枚举生成的 C# enum **不在值类型白名单里**：非必填的枚举字段生成为可空
    （缺席时上线 `null`，而不是发一个「看起来像值」的默认成员名）。
  * `array.items` / `additionalProperties` 自身 `nullable: true` → 逐字映射成
    `List<T?>` / `Dictionary<string, T?>`（不把元素的空性抹掉）。
  * OpenAPI 3.0：`readOnly` 属性的 `required` 只对响应生效，`writeOnly` 只对请求生效。
    生成器按 schema 在客户端实际出现的方向判定；同一 schema 在两个方向需要不同的
    required 集合时**直接报错**（不能悄悄二选一）。
  * 只接受 OpenAPI 常见的「单个 `$ref` + `nullable: true`」allOf 包装，映射为可空具名类型；
    任何多分支/带兄弟字段的组合仍拒绝。
  * 方向化的读/写约束（`readOnly` 字段出现在请求方向、`writeOnly` 出现在响应方向）需要
    「一个 schema 两个方向类型」或 `JsonIgnore` 支持，生成器**拒绝产出**而不是假装没看见。

不做静默降级的形状（一律 fail-closed，宁可刷新时停下来问）：内联对象属性、`allOf`/`oneOf`/
`anyOf`/`not`（单个 nullable `$ref` 包装除外）、`properties` 与 `additionalProperties` 同时出现、具名对象根上的 typed
`additionalProperties`（允许任意额外键）、path/header/cookie 参数上的内联 `enum`、整数枚举
（契约没给成员名，臆造名字等于编造接口）、字符串枚举取值无法与 C# 成员名逐字相同
（`JsonStringEnumConverter` 按成员名上线，改名就是改线格式）、operation 请求体/响应体根
不是 `$ref`、以及 path/header/cookie 上未建模的 operation 参数 enum。
query 参数还支持标量字符串枚举和 `style=form`、默认 explode 的可重复字符串枚举数组；其它数组形状仍拒绝产出。

输出固定 UTF-8 + LF（`newline="\n"`）：Windows 上刷新与 Linux 上 CI 复跑必须逐字节相同。

类型映射（C#）：
  string → string；string/date-time → System.DateTimeOffset；string/date → System.DateOnly
  integer int32 / 无 format → int；integer int64 → long
  number float → float；number double / 无 format → double
  boolean → bool；array → System.Collections.Generic.List<T>
  object + additionalProperties → System.Collections.Generic.Dictionary<string, T>
  无 type 的自由 object（如 `{"nullable": true}` 的 rawJson）→ System.Text.Json.JsonElement
  string enum → C# enum（[JsonConverter(JsonStringEnumConverter)]，wire 值即成员名）
  integer enum → int（契约没有给成员名，臆造名字等于编造接口）
  内联 object / allOf / oneOf / anyOf → 直接报错（尚未支持，不能产出半个类型）
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DEFAULT_CONTRACT = REPO_ROOT / "contract" / "openapi.json"
DEFAULT_OPERATIONS = REPO_ROOT / "scripts" / "contract" / "client-operations.json"

MODELS_RELATIVE_PATH = Path("src/client-windows/Pim.Client.Core/Contract/ContractModels.cs")
OPERATIONS_RELATIVE_PATH = Path("src/client-windows/Pim.Client.Core/Contract/ContractOperations.cs")

NAMESPACE = "Pim.Client.Core.Contract"
CONTRACT_BASE_PATH = "/api/v1"
HTTP_METHODS = ("get", "post", "put", "delete", "patch", "head", "options", "trace")

JSON_PROPERTY = "System.Text.Json.Serialization.JsonPropertyName"
JSON_CONVERTER = "System.Text.Json.Serialization.JsonConverter"
JSON_STRING_ENUM = "System.Text.Json.Serialization.JsonStringEnumConverter"

CSHARP_KEYWORDS = {
    "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked", "class",
    "const", "continue", "decimal", "default", "delegate", "do", "double", "else", "enum", "event",
    "explicit", "extern", "false", "finally", "fixed", "float", "for", "foreach", "goto", "if",
    "implicit", "in", "int", "interface", "internal", "is", "lock", "long", "namespace", "new",
    "null", "object", "operator", "out", "override", "params", "private", "protected", "public",
    "readonly", "ref", "return", "sbyte", "sealed", "short", "sizeof", "stackalloc", "static",
    "string", "struct", "switch", "this", "throw", "true", "try", "typeof", "uint", "ulong",
    "unchecked", "unsafe", "ushort", "using", "virtual", "void", "volatile", "while",
}


class GenerationError(Exception):
    """生成前置条件不满足（契约/清单不一致等）——必须报错，不能产出半张契约。"""


# --------------------------------------------------------------------------- #
# 契约读取
# --------------------------------------------------------------------------- #
def load_contract(path: Path) -> dict:
    if not path.is_file():
        raise GenerationError(f"契约快照不存在：{path}")
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:  # pragma: no cover - 防御性分支
        raise GenerationError(f"契约快照不是合法 JSON：{path}: {exc}") from exc


def load_operations(path: Path) -> list[dict]:
    if not path.is_file():
        raise GenerationError(f"operation 清单不存在：{path}")
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except json.JSONDecodeError as exc:
        raise GenerationError(f"operation 清单不是合法 JSON：{path}: {exc}") from exc
    operations = data.get("operations")
    if not isinstance(operations, list) or not operations:
        raise GenerationError(f"operation 清单为空或形状不对：{path}")

    seen: set[tuple[str, str]] = set()
    seen_names: set[str] = set()
    for entry in operations:
        method = str(entry.get("method", "")).lower()
        op_path = str(entry.get("path", ""))
        client_name = str(entry.get("apiClient", ""))
        if method not in HTTP_METHODS or not op_path.startswith("/") or not client_name:
            raise GenerationError(f"operation 清单条目形状不对：{entry}")
        key = (method.upper(), op_path)
        if key in seen:
            raise GenerationError(f"operation 清单有重复条目：{key}")
        seen.add(key)
        if client_name in seen_names:
            raise GenerationError(f"operation 清单有重复的 apiClient 名：{client_name}")
        seen_names.add(client_name)
    return operations


def operation_schema(contract: dict, method: str, op_path: str) -> dict:
    paths = contract.get("paths", {})
    item = paths.get(op_path)
    if item is None:
        raise GenerationError(
            f"契约里没有路径 {op_path}（客户端清单声明了它）——"
            "需要新接口时请让后端在 pim-api 实现并刷新契约，不要在客户端造一个。"
        )
    op = item.get(method.lower())
    if op is None:
        raise GenerationError(
            f"契约里 {op_path} 没有 {method.upper()} 方法（客户端清单声明了它）——"
            f"该路径已有的方法：{sorted(k.upper() for k in item if k in HTTP_METHODS)}"
        )
    return op


# --------------------------------------------------------------------------- #
# schema 闭包与方向
# --------------------------------------------------------------------------- #
def iter_refs(node) -> list[str]:
    found: list[str] = []

    def walk(value):
        if isinstance(value, dict):
            ref = value.get("$ref")
            if isinstance(ref, str):
                found.append(ref.rsplit("/", 1)[-1])
            for child in value.values():
                walk(child)
        elif isinstance(value, list):
            for child in value:
                walk(child)

    walk(node)
    return found


def single_ref(schema, what: str) -> str | None:
    """请求体/响应体的根必须是 `$ref`；内联根形状会让边界拿不到具名类型（静默丢类型）。"""
    if schema is None:
        return None
    if isinstance(schema, dict) and isinstance(schema.get("$ref"), str):
        return schema["$ref"].rsplit("/", 1)[-1]
    raise GenerationError(
        f"{what} 的 schema 根不是 $ref（内联形状生成器尚未支持，不能悄悄产出没有类型的边界）："
        f"{json.dumps(schema, sort_keys=True)[:200]}"
    )


PATH_PARAMETER_FORMATS = {
    "uuid": "uuid",            # 路由值仍是 string，但由 ContractOperation 校验 Guid 形状
    "int32": "int32",          # 路由值仍是 string，但由 ContractOperation 校验 int 形状
}

ALLOWED_REQUEST_HEADERS = {
    "X-Pim-Lease-Token": "uuid",
    "X-Pim-Fencing-Token": "int64",
    "X-Pim-Device-Id": "plain-string",
}

SEGMENT_CONTENT_PATH = "/api/v1/native-notes/asr-routing/leases/{leaseId}/segments/{segmentIndex}/content"
NOTE_MATERIAL_FILE_PATH = "/api/v1/native-notes/versions/{versionId}/files/{fileIndex}"
NOTE_MATERIAL_PART_PATH = "/api/v1/native-notes/versions/{versionId}/files/{fileIndex}/parts/{partIndex}"
MAP_TILE_PATH = "/api/v1/tiles/{z}/{x}/{y}.png"
NOTIFICATION_DEVICE_HEADER_PATHS = {
    ("GET", "/api/v1/notifications"),
    ("GET", "/api/v1/notifications/preferences"),
    ("PUT", "/api/v1/notifications/preferences"),
    ("GET", "/api/v1/notifications/{id}"),
    ("POST", "/api/v1/notifications/{id}/clicked"),
    ("POST", "/api/v1/notifications/{id}/dismiss"),
}

RESPONSE_HEADER_KINDS = {
    # actual 9e96: these six response headers are plain `{type: string}` —
    # transport 层做严格 parse/identity 校验，生成器不猜造 uuid format。
    "X-Content-SHA256": "plain-string",
    "X-Pim-Attempt-Id": "plain-string",
    "X-Pim-Fencing-Token": "int64",
    "X-Pim-Lease-Id": "plain-string",
    "X-Pim-Node-Id": "plain-string",
    "X-Pim-Owner-Id": "plain-string",
    "X-Pim-Samples": "int64",
    "X-Pim-Segment-Index": "int32",
    "X-Pim-Source-File-Index": "int32",
    "X-Pim-Source-Offset-Samples": "int64",
    "X-Pim-Source-SHA256": "plain-string",
    "X-Pim-Version-Id": "plain-string",
}

NOTE_MATERIAL_FILE_HEADER_KINDS = {
    "Cache-Control": "plain-string",
    "Content-Disposition": "plain-string",
    "X-Content-SHA256": "sha256",
    "X-Content-Type-Options": "plain-string",
}

BINARY_RESPONSE_BOUNDARIES = {
    MAP_TILE_PATH: ("image/png", {}),
    SEGMENT_CONTENT_PATH: ("audio/wav", RESPONSE_HEADER_KINDS),
    NOTE_MATERIAL_FILE_PATH: (
        (
            "application/json",
            "application/octet-stream",
            "audio/ogg",
            "audio/wav",
            "image/jpeg",
            "image/png",
            "image/webp",
            "text/markdown; charset=utf-8",
        ),
        NOTE_MATERIAL_FILE_HEADER_KINDS,
    ),
}


def query_enum_reference(parameter: dict, op_path: str, name: str,
                         contract: dict | None) -> tuple[str, list[str]]:
    """Resolve the one TASK-01 query enum whose values are enforced at runtime."""
    schema = parameter.get("schema") or {}
    ref = schema.get("$ref")
    unsupported_siblings = sorted(key for key in schema if key != "$ref" and not key.startswith("x-"))
    if unsupported_siblings:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 的 schema $ref 带未建模兄弟约束 "
            f"（{', '.join(unsupported_siblings)}）：拒绝产出。")
    if not isinstance(ref, str) or not ref.startswith("#/components/schemas/"):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 的 schema $ref 不是本地具名 schema：拒绝产出。")
    prefix = "#/components/schemas/"
    enum_name = ref[len(prefix):]
    if not enum_name or "/" in enum_name or "~" in enum_name or contract is None:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 无法解析 schema $ref：拒绝产出。")
    if (op_path, name, enum_name) != (
            "/api/v1/native-notes/task-suggestions", "status", "NoteTaskSuggestionStatusDto"):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 不在唯一已建模的 TASK-01 query enum 边界内：拒绝产出。")
    enum_schema = contract.get("components", {}).get("schemas", {}).get(enum_name)
    if not isinstance(enum_schema, dict):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 引用了不存在的 schema {enum_name}：拒绝产出。")
    allowed_keys = {"type", "enum", "description", "title", "deprecated"}
    unknown = sorted(key for key in enum_schema if key not in allowed_keys and not key.startswith("x-"))
    values = enum_schema.get("enum")
    if unknown or enum_schema.get("type") != "string" or not isinstance(values, list) \
            or not values or any(not isinstance(value, str) or not value for value in values) \
            or len(values) != len(set(values)):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 引用的 schema {enum_name} 不是受支持的唯一值字符串枚举：拒绝产出。")
    for value in values:
        member, custom = wire_enum_member_name(value, enum_name)
        if custom or member != value:
            raise GenerationError(
                f"query 枚举 {enum_name} 的 wire 值 {value!r} 不能安全映射为 C# enum：拒绝产出。")
    return enum_name, values


def query_enum_array_values(parameter: dict, op_path: str, name: str) -> list[str]:
    """Validate a repeatable query enum array and return its exact wire values."""
    schema = parameter.get("schema") or {}
    style = parameter.get("style")
    if style not in (None, "form"):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 是数组但 style={style!r}："
            "生成器只支持 form 重复参数。")
    if "explode" in parameter and parameter["explode"] is not True:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 是数组但 explode 不是 true："
            "生成器只支持重复同名参数，拒绝输出逗号拼接等其它线格式。")

    schema_unknown = sorted(
        key for key in schema if key not in {"type", "items"} and not key.startswith("x-"))
    if schema_unknown:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 数组 schema 带生成器无法表达的键"
            f"（{', '.join(schema_unknown)}）：拒绝产出。")
    if schema.get("type") != "array":
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 不是 type=array：拒绝产出。")

    items = schema.get("items")
    if not isinstance(items, dict):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 数组缺少 items schema：拒绝产出。")
    item_unknown = sorted(
        key for key in items
        if key not in {"type", "enum", "description", "title", "deprecated"}
        and not key.startswith("x-"))
    values = items.get("enum")
    if item_unknown or items.get("type") != "string" \
            or not isinstance(values, list) \
            or not values \
            or any(not isinstance(value, str) or not value for value in values) \
            or len(values) != len(set(values)):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 只支持带唯一字符串 enum 的数组 items：拒绝产出。")
    return values


def query_inline_enum_values(parameter: dict, op_path: str, name: str) -> list[str]:
    """Validate a scalar inline query enum without dropping its allowed values."""
    schema = parameter.get("schema") or {}
    if parameter.get("in") != "query":
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 不是 query 参数：拒绝生成内联枚举。")

    schema_unknown = sorted(
        key for key in schema
        if key not in {
            "type", "enum", "description", "example", "title",
            "deprecated", "default", "nullable",
        } and not key.startswith("x-"))
    values = schema.get("enum")
    if schema_unknown or schema.get("type") != "string" \
            or schema.get("nullable") is True \
            or not isinstance(values, list) \
            or not values \
            or any(not isinstance(value, str) or not value for value in values) \
            or len(values) != len(set(values)):
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 只支持非空且唯一的标量字符串 enum：拒绝产出。")

    for annotation in ("example", "default"):
        if annotation in schema and (
                not isinstance(schema[annotation], str) or schema[annotation] not in values):
            raise GenerationError(
                f"operation {op_path} 的参数 {name} 的 {annotation} 不属于 enum：拒绝产出。")

    if parameter.get("style") not in (None, "form") \
            or parameter.get("explode") is False \
            or parameter.get("allowReserved") is True:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 使用了未建模的 query 序列化规则：拒绝产出。")
    return values


def query_enum_values(parameter: dict, op_path: str, name: str,
                      contract: dict | None) -> list[str]:
    schema = parameter.get("schema") or {}
    if schema.get("$ref") is not None:
        return query_enum_reference(parameter, op_path, name, contract)[1]
    return query_inline_enum_values(parameter, op_path, name)


def validate_parameter_schema(parameter: dict, op_path: str, name: str,
                              contract: dict | None = None,
                              allow_query_enum_ref: bool = False,
                              allow_query_array_enum: bool = False) -> tuple[str, str]:
    """返回 (C# 类型, 形状校验名)。只接受实际契约里出现的参数类型，
    且只有一小撮 format 能映射成可执行校验；其它形状一律拒绝。"""
    schema = parameter.get("schema") or {}
    if schema.get("type") == "array":
        if not allow_query_array_enum:
            raise GenerationError(
                f"operation {op_path} 的参数 {name} 是数组：只有 query 的字符串枚举数组已建模。")
        query_enum_array_values(parameter, op_path, name)
        return "System.Collections.Generic.IReadOnlyList<string>", "enum-array"
    if "enum" in schema:
        query_inline_enum_values(parameter, op_path, name)
        return "string", "enum"
    allowed_keys = {"$ref", "type", "format", "description", "example", "title", "deprecated", "default", "nullable"}
    unknown = sorted(key for key in schema if key not in allowed_keys and not key.startswith("x-"))
    if unknown:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 的 schema 带生成器无法表达的键"
            f"（{', '.join(unknown)}）：拒绝静默丢掉契约约束。"
        )
    if schema.get("$ref") is not None:
        if allow_query_enum_ref:
            enum_name, _ = query_enum_reference(parameter, op_path, name, contract)
            return enum_name, "enum"
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 的 schema 用了 $ref：拒绝产出。")
    if schema.get("nullable") is True:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 声明为 nullable：拒绝产出。"
        )
    if "content" in parameter:
        raise GenerationError(
            f"operation {op_path} 的参数 {name} 用 content 描述（而非 schema）：拒绝产出。"
        )
    for forbidden in ("enum", "pattern", "minimum", "maximum", "minLength", "maxLength", "items"):
        if forbidden in schema:
            raise GenerationError(
                f"operation {op_path} 的参数 {name} 带 {forbidden} 约束：生成器尚无对应校验，拒绝产出。"
            )
    kind = schema.get("type")
    fmt = schema.get("format")
    if kind == "string" and fmt == "uuid":
        return "System.Guid", "uuid"
    if kind == "string" and fmt is None:
        # 兼容历史 plain-string path 参数；typed 校验属于 transport 层。
        return "string", "plain-string"
    if kind == "string" and fmt == "date-time":
        return "System.DateTimeOffset", "date-time"
    if kind == "integer" and fmt in ("int32", "int64"):
        csharp = "int" if fmt == "int32" else "long"
        return csharp, fmt
    if kind == "boolean":
        return "bool", "boolean"
    if parameter.get("in") == "query" and kind == "number" and fmt == "double":
        return "double", "double"
    raise GenerationError(
        f"operation {op_path} 的参数 {name} 是 type={kind!r} format={fmt!r}："
        "生成器只支持 uuid / date-time / plain string / boolean / int32 / int64 参数及 double 查询参数，"
        "拒绝静默丢掉约束。"
    )


def effective_parameters(op: dict, op_path: str, path_item: dict | None = None) -> list[dict]:
    """合并 Path Item / operation 参数，按 OpenAPI 规则让 operation 级覆盖同名同位置参数。"""
    merged: dict[tuple[str, str], dict] = {}
    for source_name, source in (
        ("path item", list((path_item or {}).get("parameters") or [])),
        ("operation", list(op.get("parameters") or [])),
    ):
        seen_in_source: set[tuple[str, str]] = set()
        for parameter in source:
            name = str(parameter.get("name") or "")
            location = str(parameter.get("in") or "")
            key = (location, name)
            if key in seen_in_source:
                raise GenerationError(
                    f"operation {op_path} 的 {source_name} 重复声明参数 {location}:{name}，拒绝产出。")
            seen_in_source.add(key)
            merged[key] = parameter
    return list(merged.values())


def validate_parameters(op: dict, op_path: str, path_item: dict | None = None,
                        method: str = "", contract: dict | None = None) -> None:
    """支持标量 path/query 与已建模 header；cookie 和未建模形状一律 fail-closed。"""
    parameters = effective_parameters(op, op_path, path_item)
    for parameter in parameters:
        name = parameter.get("name")
        location = parameter.get("in")

        if not isinstance(name, str) or not name:
            raise GenerationError(f"operation {op_path} 的参数缺少有效 name：{parameter}")
        if "$ref" in parameter:
            raise GenerationError(
                f"operation {op_path} 的 {location} 参数 {name} 用了 $ref："
                "生成器尚未解析 components.parameters，拒绝产出。")
        if "content" in parameter:
            raise GenerationError(
                f"operation {op_path} 的 {location} 参数 {name} 用 content 描述（而非 schema），拒绝产出。")
        if "required" in parameter and not isinstance(parameter["required"], bool):
            raise GenerationError(
                f"operation {op_path} 的参数 {name} 的 required 不是布尔值：拒绝产出。")

        if location == "path":
            if f"{{{name}}}" not in op_path:
                raise GenerationError(
                    f"operation {op_path} 声明了 path 参数 {name}，但它不在路径模板里 —— 会被静默丢掉。"
                )
            if parameter.get("required") is not True:
                raise GenerationError(
                    f"operation {op_path} 的 path 参数 {name} 不是 required=true：拒绝产出。"
                )
            validate_parameter_schema(parameter, op_path, name, contract)
            continue

        if location == "query":
            validate_parameter_schema(
                parameter, op_path, name, contract,
                allow_query_enum_ref=(method == "GET" and
                                      op_path == "/api/v1/native-notes/task-suggestions" and
                                      name == "status"),
                allow_query_array_enum=True)
            continue

        if location == "header":
            notification_device_header = (
                name == "X-Pim-Device-Id"
                and (method, op_path) in NOTIFICATION_DEVICE_HEADER_PATHS
            )
            segment_content_header = method == "GET" and op_path == SEGMENT_CONTENT_PATH
            if not (notification_device_header or segment_content_header):
                raise GenerationError(
                    f"operation {op_path} 带 header 参数（{name}）："
                    "只有显式通知设备 header 和 segment content header 已建模，拒绝产出。"
                )
            required = parameter.get("required") is True
            if (name not in ALLOWED_REQUEST_HEADERS
                    or (segment_content_header and not required)
                    or (notification_device_header and required)):
                raise GenerationError(
                    f"operation {op_path} 的 header 参数（{name}）required 形状与允许的契约不一致。"
                )
            _, shape = validate_parameter_schema(parameter, op_path, name, contract)
            if shape != ALLOWED_REQUEST_HEADERS[name]:
                raise GenerationError(
                    f"operation {op_path} 的 header {name} 形状 {shape} 与已建模形状不一致。"
                )
            continue

        raise GenerationError(
            f"operation {op_path} 带 {location} 参数（{name}），"
            "生成器只支持 path/query 参数、显式通知设备 header 和 segment content header —— 需要先扩展显式方法签名。"
        )


def validate_response_header_schema(
        header_name: str,
        schema: dict,
        expected_kind: str,
        op_path: str) -> str:
    """Validate one modeled response header without dropping wire constraints."""
    allowed_keys = {
        "type", "format", "description", "example", "title", "deprecated",
        "default", "nullable", "pattern",
    }
    unknown = sorted(key for key in schema if key not in allowed_keys and not key.startswith("x-"))
    if unknown:
        raise GenerationError(
            f"operation {op_path} 的响应头 {header_name} 带生成器无法表达的键"
            f"（{', '.join(unknown)}）：拒绝静默丢掉契约约束。"
        )
    if schema.get("type") != "string":
        return validate_parameter_schema(
            {"name": header_name, "in": "header", "schema": schema},
            op_path,
            f"response header {header_name}")[1]
    if schema.get("format") is not None or schema.get("nullable") is True:
        raise GenerationError(
            f"operation {op_path} 的响应头 {header_name} 使用了未建模的 format/nullable。"
        )

    pattern = schema.get("pattern")
    if expected_kind == "sha256":
        if pattern != "^[0-9a-f]{64}$":
            raise GenerationError(
                f"operation {op_path} 的响应头 {header_name} 必须是 lowercase SHA-256 pattern。"
            )
        return "sha256"

    if pattern is not None:
        raise GenerationError(
            f"operation {op_path} 的响应头 {header_name} 带 pattern，但未建模为 sha256。"
        )
    return "plain-string"


def validate_binary_response(
        op_path: str,
        response: dict,
        media_types: tuple[str, ...] | str,
        header_kinds: dict[str, str]) -> None:
    """Require the exact binary media types and exact modeled response headers."""
    allowed = (media_types,) if isinstance(media_types, str) else media_types
    content = response.get("content") or {}
    if set(content.keys()) != set(allowed):
        raise GenerationError(
            f"operation {op_path} 的 200 响应必须恰好使用 {sorted(allowed)}："
            f"{sorted(content.keys())}"
        )
    # ASP.NET describes the PNG returned by Results.File as Produces<byte[]>.
    expected_format = "byte" if op_path == MAP_TILE_PATH else "binary"
    for media_type in content:
        schema = content[media_type].get("schema") or {}
        if schema != {"type": "string", "format": expected_format}:
            raise GenerationError(
                f"operation {op_path} 的 200 {media_type} 必须是 string/{expected_format} 根 schema。"
            )

    headers = response.get("headers") or {}
    if set(headers.keys()) != set(header_kinds):
        raise GenerationError(
            f"operation {op_path} 的 200 响应头必须恰好是已建模的 "
            f"{len(header_kinds)} 个：{sorted(headers.keys())}"
        )
    for header_name, expected_kind in header_kinds.items():
        actual = validate_response_header_schema(
            header_name,
            headers[header_name].get("schema") or {},
            expected_kind,
            op_path)
        if actual != expected_kind:
            raise GenerationError(
                f"operation {op_path} 的 200 响应头 {header_name} 形状是 {actual}，"
                f"与已建模的 {expected_kind} 不一致。"
            )


def lift_inline_enums(contract: dict, operations: list[dict]) -> None:
    """Give property-level string enums deterministic component names.

    OpenAPI often places an enum directly on a response/request property. The C#
    model needs a named enum so its wire values can be checked by the compiler.
    Lifting is purely mechanical: all other property constraints must already be
    representable, otherwise generation still fails closed.
    """
    schemas = contract.get("components", {}).get("schemas", {})
    additions: dict[str, dict] = {}
    roots: set[str] = set()
    for entry in operations:
        method = str(entry["method"]).upper()
        op_path = str(entry["path"])
        op = operation_schema(contract, method, op_path)
        request_schema = json_request_schema(op)
        if request_schema is not None:
            roots.update(iter_refs(request_schema))
        for response_schema in success_response_schemas(op, op_path):
            roots.update(iter_refs(response_schema))
    selected_schemas = collect_closure(schemas, roots)

    def lift(schema: dict, proposed_name: str, owner: str) -> dict:
        if not isinstance(schema, dict):
            return schema

        if "enum" in schema:
            if schema.get("type") != "string":
                raise GenerationError(
                    f"{owner} 的内联枚举不是字符串枚举，契约没有给出成员名：拒绝产出。")
            unsupported = set(schema) - {
                "type", "enum", "nullable", "description", "title", "deprecated",
            }
            if unsupported:
                raise GenerationError(
                    f"{owner} 的内联枚举带生成器无法表达的约束 "
                    f"{sorted(unsupported)}：拒绝静默丢掉契约约束。")
            enum_schema = {
                key: value for key, value in schema.items()
                if key not in {"nullable"}
            }
            existing = schemas.get(proposed_name) or additions.get(proposed_name)
            if existing is not None and existing != enum_schema:
                raise GenerationError(
                    f"内联枚举命名冲突：{proposed_name} 已存在且形状不同。")
            additions[proposed_name] = enum_schema
            lifted = {"$ref": f"#/components/schemas/{proposed_name}"}
            if schema.get("nullable") is True:
                return {"allOf": [lifted], "nullable": True}
            return lifted

        if schema.get("type") == "array" and isinstance(schema.get("items"), dict):
            result = dict(schema)
            result["items"] = lift(schema["items"], proposed_name + "Item", owner + ".items")
            return result

        if (schema.get("type") == "object"
                and isinstance(schema.get("additionalProperties"), dict)):
            result = dict(schema)
            result["additionalProperties"] = lift(
                schema["additionalProperties"],
                proposed_name + "Value",
                owner + ".additionalProperties")
            return result

        return schema

    for schema_name in sorted(selected_schemas):
        schema = schemas.get(schema_name)
        if not isinstance(schema, dict) or schema.get("type") != "object":
            continue
        properties = schema.get("properties")
        if not isinstance(properties, dict):
            continue
        updated = dict(properties)
        changed = False
        for property_name, property_schema in properties.items():
            proposed = schema_name + pascal_case(property_name, "属性名").lstrip("@")
            replacement = lift(
                property_schema, proposed, f"{schema_name}.{property_name}")
            if replacement is not property_schema:
                updated[property_name] = replacement
                changed = True
        if changed:
            replacement_schema = dict(schema)
            replacement_schema["properties"] = updated
            schemas[schema_name] = replacement_schema

    schemas.update(additions)


def json_request_schema(op: dict):
    body = op.get("requestBody") or {}
    media = (body.get("content") or {}).get("application/json")
    return media.get("schema") if media else None


def request_body_media_type(op: dict, op_path: str) -> str | None:
    """返回已建模的请求媒体类型；JSON 与唯一笔记材料二进制分片之外一律拒绝。"""
    body = op.get("requestBody")
    if body is None:
        return None
    if body.get("required") is not True:
        raise GenerationError(f"operation {op_path} 的请求体不是 required=true：拒绝产出。")
    content = body.get("content") or {}
    media_types = sorted(content)
    if media_types == ["application/json"]:
        return "application/json"
    if (media_types == ["application/octet-stream"]
            and op_path == NOTE_MATERIAL_PART_PATH
            and content["application/octet-stream"].get("schema")
                == {"type": "string", "format": "binary"}):
        return "application/octet-stream"
    raise GenerationError(
        f"operation {op_path} 的请求体媒体类型未建模：{media_types}；"
        "只支持 application/json 与已声明的笔记材料二进制分片。")


def success_response_schemas(op: dict, op_path: str = "") -> list[dict]:
    result = []
    has_responses = False
    for status, response in (op.get("responses") or {}).items():
        if not str(status).startswith("2"):
            continue
        has_responses = True
        boundary = BINARY_RESPONSE_BOUNDARIES.get(op_path)
        if boundary is not None and str(status) == "200":
            media_type, header_kinds = boundary
            validate_binary_response(op_path, response, media_type, header_kinds)
            continue
        media = (response.get("content") or {}).get("application/json")
        if media is None or media.get("schema") is None:
            raise GenerationError(f"operation 的 {status} 响应不是 application/json（生成器只支持 JSON 边界）")
        if (response.get("headers") or {}):
            raise GenerationError(
                f"operation {op_path} 的 {status} JSON 响应带 header："
                "生成器只对 segment content 的 12 个响应头建模，拒绝静默丢掉。"
            )
        single_ref(media["schema"], f"{status} 响应")
        result.append(media["schema"])
    if not has_responses:
        raise GenerationError("operation 没有任何 2xx 响应")
    return result


def collect_closure(schemas: dict, roots: set[str]) -> set[str]:
    closure: set[str] = set()
    stack = list(roots)
    while stack:
        name = stack.pop()
        if name in closure:
            continue
        schema = schemas.get(name)
        if schema is None:
            raise GenerationError(f"契约 components.schemas 里没有 {name}")
        closure.add(name)
        stack.extend(child for child in iter_refs(schema) if child not in closure)
    return closure


def schema_directions(contract: dict, operations: list[dict]) -> tuple[dict[str, set[str]], dict[str, dict]]:
    """返回 (schema → 出现方向集合, "METHOD path" → 元信息)。"""
    schemas = contract.get("components", {}).get("schemas", {})
    request_roots: set[str] = set()
    response_roots: set[str] = set()
    meta: dict[str, dict] = {}

    for entry in operations:
        method = str(entry["method"]).upper()
        op_path = str(entry["path"])
        op = operation_schema(contract, method, op_path)
        validate_parameters(
            op, op_path, contract.get("paths", {}).get(op_path), method, contract)

        for parameter in effective_parameters(op, op_path, contract.get("paths", {}).get(op_path)):
            if parameter.get("in") == "query" and (parameter.get("schema") or {}).get("$ref"):
                if method != "GET":
                    raise GenerationError(
                        f"operation {method} {op_path} 的 query enum 尚未建模：拒绝产出。")
                enum_name, _ = query_enum_reference(
                    parameter, op_path, str(parameter.get("name") or ""), contract)
                request_roots.add(enum_name)

        request_media_type = request_body_media_type(op, op_path)
        request_schema = json_request_schema(op)
        if request_schema is not None:
            single_ref(request_schema, f"{method} {op_path} 请求体")
            request_roots.update(iter_refs(request_schema))

        response_schemas = success_response_schemas(op, op_path)
        for schema in response_schemas:
            response_roots.update(iter_refs(schema))

        meta[f"{method} {op_path}"] = {
            "operation": op,
            "requestMediaType": request_media_type,
            "requestSchema": request_schema,
            "responseSchemas": response_schemas,
        }

    request_closure = collect_closure(schemas, request_roots)
    response_closure = collect_closure(schemas, response_roots)

    directions: dict[str, set[str]] = {}
    for name in sorted(request_closure | response_closure):
        found = set()
        if name in request_closure:
            found.add("request")
        if name in response_closure:
            found.add("response")
        directions[name] = found
    return directions, meta


# --------------------------------------------------------------------------- #
# C# 标识符与类型映射
# --------------------------------------------------------------------------- #
def split_words(raw: str) -> list[str]:
    return [part for part in re.split(r"[^0-9A-Za-z]+", raw) if part]


def pascal_case(raw: str, what: str) -> str:
    words = split_words(raw)
    if not words:
        raise GenerationError(f"{what} 无法转成 C# 标识符：{raw!r}")
    name = "".join(word[:1].upper() + word[1:] for word in words)
    if name[0].isdigit():
        name = "_" + name
    return "@" + name if name in CSHARP_KEYWORDS else name


def enum_member_name(value: str, enum_name: str) -> str:
    """枚举成员名必须与契约里的 wire 值**逐字相同**。

    `JsonStringEnumConverter`（无命名策略）上线时写的是**成员名**，所以任何
    「PascalCase 化」都会静默改掉线格式（例如契约值 `low` 变成上线 `Low`）。
    net8.0 没有 `[JsonStringEnumMemberName]`，因此这里只能要求成员名 == wire 值；
    不满足就拒绝产出，而不是产出一个线格式不对的枚举。
    """
    if not value:
        raise GenerationError(f"契约枚举 {enum_name} 有空取值，无法生成")
    name = value
    if not (name[0].isalpha() or name[0] == "_") or not all(ch.isalnum() or ch == "_" for ch in name):
        raise GenerationError(
            f"契约枚举 {enum_name} 的取值 {value!r} 不能直接作为 C# 成员名"
            "（net8.0 的 JsonStringEnumConverter 按成员名上线，改名就是改线格式）："
            "需要后端把取值改成合法标识符，或改用自定义 converter。"
        )
    return "@" + name if name in CSHARP_KEYWORDS else name


def wire_enum_member_name(value: str, enum_name: str) -> tuple[str, bool]:
    """Return a C# member plus whether a wire-value converter is required."""
    if value and (value[0].isalpha() or value[0] == "_") and all(
            ch.isalnum() or ch == "_" for ch in value):
        return enum_member_name(value, enum_name), False
    name = "".join(ch if ch.isalnum() or ch == "_" else "_" for ch in value)
    if not name:
        name = "_"
    if not (name[0].isalpha() or name[0] == "_"):
        name = "_" + name
    return enum_member_name(name, enum_name), True


def scalar_type(schema: dict) -> str:
    kind = schema.get("type")
    fmt = schema.get("format")
    if kind == "string":
        if fmt == "date-time":
            return "System.DateTimeOffset"
        if fmt == "date":
            return "System.DateOnly"
        if fmt in ("binary", "byte"):
            return "byte[]"
        return "string"
    if kind == "integer":
        return "long" if fmt == "int64" else "int"
    if kind == "number":
        return "float" if fmt == "float" else "double"
    if kind == "boolean":
        return "bool"
    raise GenerationError(f"无法映射的标量类型：{json.dumps(schema, sort_keys=True)}")


def csharp_type(schema: dict) -> str:
    """把 schema（属性或根 schema）映射成 C# 类型（不含可空标记）。"""
    if not isinstance(schema, dict):
        raise GenerationError(f"schema 形状不对：{schema!r}")

    ref = schema.get("$ref")
    if isinstance(ref, str):
        return ref.rsplit("/", 1)[-1]

    all_of = schema.get("allOf")
    wrapper_keys = set(schema) - {"allOf", "nullable", "type", "description", "title", "deprecated"}
    if (isinstance(all_of, list)
            and len(all_of) == 1
            and isinstance(all_of[0], dict)
            and set(all_of[0]) == {"$ref"}
            and isinstance(all_of[0]["$ref"], str)
            and schema.get("nullable") is True
            and schema.get("type") in (None, "object")
            and not wrapper_keys):
        # OpenAPI 3.0 里常见的 nullable 具名引用包装；除这个精确形状外不猜测组合语义。
        return all_of[0]["$ref"].rsplit("/", 1)[-1]

    for combinator in ("allOf", "oneOf", "anyOf", "not"):
        if combinator in schema:
            raise GenerationError(
                f"契约里出现 {combinator}，生成器尚未支持（不能产出半个类型）："
                f"{json.dumps(schema, sort_keys=True)[:200]}"
            )

    if "enum" in schema:
        raise GenerationError(
            "契约里出现**内联** enum（属性/元素级），生成器尚未支持（需要先决定命名规则）："
            f"{json.dumps(schema, sort_keys=True)[:200]}"
        )

    kind = schema.get("type")
    if kind == "array":
        items = schema.get("items")
        if not isinstance(items, dict):
            raise GenerationError(f"array 没有 items：{json.dumps(schema, sort_keys=True)}")
        return f"System.Collections.Generic.List<{element_type(items)}>"
    if kind == "object":
        additional = schema.get("additionalProperties")
        if isinstance(additional, dict):
            if "properties" in schema:
                # 同时有具名字段与自由键：只映射成字典会**静默丢掉** properties。
                raise GenerationError(
                    "契约里同一个对象同时有 properties 与 additionalProperties，生成器尚未支持"
                    f"（二选一会静默丢字段）：{json.dumps(schema, sort_keys=True)[:200]}"
                )
            return f"System.Collections.Generic.Dictionary<string, {element_type(additional)}>"
        if "properties" in schema:
            raise GenerationError(
                "契约里出现内联对象属性，生成器尚未支持（需要先决定命名规则）："
                f"{json.dumps(schema, sort_keys=True)[:200]}"
            )
        return "System.Text.Json.JsonElement"
    if kind is None:
        # 契约里的「自由 object」写法：`{"nullable": true}`（untyped / 任意 JSON，例如 rawJson）。
        if not schema.get("properties") and "enum" not in schema:
            return "System.Text.Json.JsonElement"
        raise GenerationError(f"无法映射的无类型 schema：{json.dumps(schema, sort_keys=True)[:200]}")
    return scalar_type(schema)


def element_type(schema: dict) -> str:
    """数组元素 / 字典值：契约允许该元素为 null 时保留可空标记（不抹掉空性）。"""
    mapped = csharp_type(schema)
    if schema.get("nullable") and not mapped.endswith("?"):
        return f"{mapped}?"
    return mapped


def is_value_type(csharp: str) -> bool:
    if csharp.endswith("?"):
        return True
    if csharp in ("string", "byte[]") or csharp.startswith("System.Collections.Generic."):
        return False
    return csharp.split("<")[0] in (
        "int", "long", "double", "float", "bool",
        "System.DateTimeOffset", "System.DateOnly", "System.Text.Json.JsonElement",
    )


def reject_direction_only_property(schema_name: str, name: str, prop: dict, directions: set[str]) -> None:
    """readOnly 字段出现在请求方向（或 writeOnly 出现在响应方向）需要方向化类型才能表达。

    生成器不这么做，也**不允许**静默忽略：那样会让「客户端不该发这个字段」这条契约约束
    变成纸面注释（字段照发不误）。
    """
    if prop.get("readOnly") and "request" in directions:
        raise GenerationError(
            f"schema {schema_name} 的字段 {name} 是 readOnly，但它所在的 schema 也用于请求方向："
            "需要「一个 schema 两个方向类型」或 JsonIgnore 支持，生成器拒绝产出。"
        )
    if prop.get("writeOnly") and "response" in directions:
        raise GenerationError(
            f"schema {schema_name} 的字段 {name} 是 writeOnly，但它所在的 schema 也用于响应方向："
            "需要方向化类型或 JsonIgnore 支持，生成器拒绝产出。"
        )


def property_is_required(schema: dict, name: str, prop: dict, directions: set[str]) -> bool:
    required = name in (schema.get("required") or [])
    if not required:
        return False
    if prop.get("readOnly") and "request" in directions:
        # OpenAPI 3.0：readOnly 属性的 required 只对响应生效。
        return False
    if prop.get("writeOnly") and "response" in directions:
        return False
    return True


def required_names(schema: dict, directions: set[str]) -> list[str]:
    names = []
    for name, prop in sorted((schema.get("properties") or {}).items()):
        if property_is_required(schema, name, prop, directions):
            names.append(name)
    return names


def render_property(
    schema_name: str, schema: dict, contract_name: str, prop: dict, directions: set[str]
) -> list[str]:
    reject_direction_only_property(schema_name, contract_name, prop, directions)
    required = property_is_required(schema, contract_name, prop, directions)
    base_type = csharp_type(prop)
    nullable = bool(prop.get("nullable"))

    if required:
        type_name = f"{base_type}?" if nullable else base_type
        declaration = f"public required {type_name} {pascal_case(contract_name, '属性名')} {{ get; set; }}"
    elif nullable or not is_value_type(base_type):
        # 契约允许缺席：引用类型必须可空，值类型保持非空（缺席取默认值）——不额外放宽。
        type_name = f"{base_type}?" if (nullable or not is_value_type(base_type)) else base_type
        declaration = f"public {type_name} {pascal_case(contract_name, '属性名')} {{ get; set; }}"
    else:
        declaration = f"public {base_type} {pascal_case(contract_name, '属性名')} {{ get; set; }}"

    lines = [f"    /// <summary>契约字段 <c>{contract_name}</c>。</summary>"]
    if prop.get("readOnly") and contract_name in (schema.get("required") or []):
        lines.append("    // readOnly：契约 required 只对响应生效，请求方向不发该字段。")
    lines.append(f'    [{JSON_PROPERTY}("{contract_name}")]')
    lines.append(f"    {declaration}")
    return lines


def render_enum(name: str, schema: dict) -> list[str]:
    values = schema.get("enum") or []
    kind = schema.get("type")
    if kind != "string":
        joined = ", ".join(str(value) for value in values)
        raise GenerationError(
            f"契约枚举 {name} 是整数枚举（取值：{joined}），契约没有给出成员名 —— "
            "臆造名字等于编造接口，生成器拒绝产出（需要后端把它改成字符串枚举或给出成员名）。"
        )

    rendered_values: list[tuple[str, str]] = []
    needs_wire_converter = False
    seen: dict[str, str] = {}
    for value in values:
        member, custom = wire_enum_member_name(str(value), name)
        needs_wire_converter = needs_wire_converter or custom
        if member in seen:
            raise GenerationError(f"{name} 的枚举值归一化后重名：{seen[member]!r} / {value!r}")
        seen[member] = str(value)
        rendered_values.append((str(value), member))

    converter_type = f"{name}WireConverter" if needs_wire_converter else JSON_STRING_ENUM
    lines = [
        "/// <summary>",
        f"/// 契约枚举 <c>{name}</c>：wire 值由生成 converter 精确往返。",
        "/// </summary>",
        f"[{JSON_CONVERTER}(typeof({converter_type}))]",
        f"public enum {name}",
        "{",
    ]
    for _, member in rendered_values:
        lines.append(f"    {member},")
    lines.append("}")
    if needs_wire_converter:
        lines.extend([
            "",
            f"public sealed class {converter_type} : System.Text.Json.Serialization.JsonConverter<{name}>",
            "{",
            f"    public override {name} Read(ref System.Text.Json.Utf8JsonReader reader, System.Type typeToConvert, System.Text.Json.JsonSerializerOptions options)",
            "    {",
            "        if (reader.TokenType != System.Text.Json.JsonTokenType.String)",
            f"            throw new System.Text.Json.JsonException(\"{name} must be a JSON string\");",
            "        return reader.GetString() switch",
            "        {",
        ])
        for value, member in rendered_values:
            lines.append(f"            {json.dumps(value, ensure_ascii=False)} => {name}.{member},")
        lines.extend([
            f"            _ => throw new System.Text.Json.JsonException(\"Unknown {name} wire value\"),",
            "        };",
            "    }",
            "",
            f"    public override void Write(System.Text.Json.Utf8JsonWriter writer, {name} value, System.Text.Json.JsonSerializerOptions options)",
            "    {",
            "        writer.WriteStringValue(value switch",
            "        {",
        ])
        for value, member in rendered_values:
            lines.append(f"            {name}.{member} => {json.dumps(value, ensure_ascii=False)},")
        lines.extend([
            f"            _ => throw new System.Text.Json.JsonException(\"Unknown {name} value\"),",
            "        });",
            "    }",
            "}",
        ])
    return lines


def reject_root_additional_properties(name: str, schema: dict) -> None:
    """根级（具名 schema）的 typed `additionalProperties` 表示「允许任意额外键」。

    C# 的一个类表达不了这个语义（要么丢约束、要么丢具名字段），因此拒绝产出。
    `additionalProperties: false`（禁止额外键）与类的形状一致，放行。
    """
    additional = schema.get("additionalProperties")
    if isinstance(additional, dict) or additional is True:
        raise GenerationError(
            f"schema {name} 是具名对象但带 additionalProperties（允许任意额外键），"
            "C# 类无法同时表达具名字段与该约束，生成器拒绝产出。"
        )


def render_class(name: str, schema: dict, directions: set[str]) -> list[str]:
    reject_root_additional_properties(name, schema)
    lines = [f"public sealed class {name}", "{"]
    seen: dict[str, str] = {}
    for contract_name in sorted(schema.get("properties") or {}):
        prop = (schema["properties"])[contract_name]
        identifier = pascal_case(contract_name, "属性名")
        if identifier in seen:
            raise GenerationError(
                f"{name} 的字段归一化后重名：{seen[identifier]!r} / {contract_name!r}（契约里大小写不同的字段会撞到同一个 C# 属性）"
            )
        seen[identifier] = contract_name
        lines.extend(render_property(name, schema, contract_name, prop, directions))
    lines.append("}")
    return lines


def render_schema(name: str, schema: dict, directions: set[str]) -> list[str]:
    # 组合关键字必须先拦下来：schema 同时带 properties 和 allOf 时，静默忽略 allOf
    # 会生成一个「看起来对、实际少了半个契约」的类型。
    for combinator in ("allOf", "oneOf", "anyOf", "not"):
        if combinator in schema:
            raise GenerationError(
                f"schema {name} 使用了 {combinator}，生成器尚未支持（不能产出半个类型）："
                f"{json.dumps(schema, sort_keys=True)[:200]}"
            )
    kind = schema.get("type")
    if "enum" in schema:
        return render_enum(name, schema)
    if kind == "object" and "properties" in schema:
        return render_class(name, schema, directions)
    if kind == "object":
        raise GenerationError(
            f"schema {name} 是自由 object，无法生成具名 C# 类型：{json.dumps(schema, sort_keys=True)[:200]}"
        )
    raise GenerationError(f"schema {name} 的形状不受支持：{json.dumps(schema, sort_keys=True)[:200]}")


def direction_label(directions: set[str]) -> str:
    if directions == {"request", "response"}:
        return "request+response"
    return "request" if "request" in directions else "response"


# --------------------------------------------------------------------------- #
# 生成
# --------------------------------------------------------------------------- #
def generated_header(contract_sha: str) -> list[str]:
    return [
        "// ---------------------------------------------------------------------------",
        "// 本文件由工具生成，请勿手工修改 / GENERATED FILE — DO NOT EDIT BY HAND.",
        "//",
        f"//   契约快照      : contract/openapi.json (sha256 {contract_sha})",
        "//   operation 清单: scripts/contract/client-operations.json",
        "//   生成器        : scripts/contract/generate-csharp.py",
        "//   重新生成      : bash scripts/ci/generate-contract-csharp.sh",
        "//   一键刷新      : bash scripts/ci/refresh-contract.sh（快照 + 生成物同批更新）",
        "//   一致性门禁    : bash scripts/ci/check-contract-csharp.sh（CI 逐字节比对，改了就红）",
        "//",
        "// 只覆盖 operation 清单声明的 operation 的 schema 闭包；需要新接口时先让后端在",
        "// pim-api 实现并刷新契约，再往清单里加一条 —— 不要在客户端造类型。",
        "// ---------------------------------------------------------------------------",
        f"namespace {NAMESPACE};",
        "",
    ]


def generate_models(contract: dict, operations: list[dict], contract_sha: str) -> str:
    schemas = contract.get("components", {}).get("schemas", {})
    directions, _ = schema_directions(contract, operations)

    # 同一 schema 在两个方向需要不同的 required 集合时无法用「一个 C# 类型」表达 —— 报错而不是二选一。
    for name in sorted(directions):
        schema = schemas[name]
        dirs = directions[name]
        if dirs == {"request", "response"}:
            as_request = required_names(schema, {"request"})
            as_response = required_names(schema, {"response"})
            if as_request != as_response:
                raise GenerationError(
                    f"schema {name} 同时用于请求与响应，但两个方向需要的 required 集合不同"
                    f"（请求 {as_request} / 响应 {as_response}）：需要为两个方向分别命名才能生成。"
                )

    body: list[str] = []
    for name in sorted(directions):
        schema = schemas[name]
        body.append(
            f"/// <summary>契约 <c>components.schemas.{name}</c>（{direction_label(directions[name])}）。</summary>"
        )
        body.extend(render_schema(name, schema, directions[name]))
        body.append("")

    return "\n".join(generated_header(contract_sha) + body).rstrip("\n") + "\n"


def relative_to_base(full_path: str) -> str:
    """把契约里的绝对路径换算成相对 BaseAddress（`<serverUrl>/api/v1/`）的相对路径。

    BaseAddress 固定以 `/api/v1/` 结尾（见 ApiClient），因此：
      * `/api/v1/pc/tracker/health`      → `pc/tracker/health`（同一层）
      * `/api/client/shell/latest`       → `../client/shell/latest`（退回 /api/ 一层）
      * `/health`                        → `../../health`（退回 host 根两层）
    这样 `<serverUrl>/子路径/api/v1/` 这类部署也能落到 `<serverUrl>/子路径/...`，
    与改造前「先去掉 /api/v1 再拼」的语义一致。
    """
    base = CONTRACT_BASE_PATH.strip("/").split("/")
    target = full_path.lstrip("/").split("/")
    common = 0
    while common < len(base) and common < len(target) and base[common] == target[common]:
        common += 1
    ups = len(base) - common
    rest = "/".join(target[common:])
    if ups == 0:
        return rest or "./"
    return "../" * ups + rest


def operation_metadata(entry: dict, contract: dict) -> dict:
    method = str(entry["method"]).upper()
    full_path = str(entry["path"])
    op = operation_schema(contract, method, full_path)
    request_media_type = request_body_media_type(op, full_path)
    path_item = contract.get("paths", {}).get(full_path) or {}
    parameters = effective_parameters(op, full_path, path_item)
    route_kinds = []
    query_parameters = []
    request_headers = []
    for parameter in parameters:
        name = str(parameter.get("name") or "")
        location = parameter.get("in")
        _, shape = validate_parameter_schema(
            parameter, full_path, name, contract,
            allow_query_enum_ref=(
                method == "GET" and location == "query" and
                full_path == "/api/v1/native-notes/task-suggestions" and
                name == "status"),
            allow_query_array_enum=(location == "query"))
        if parameter.get("in") == "path":
            route_kinds.append((name, shape))
        elif parameter.get("in") == "query":
            if shape == "enum":
                allowed_values = query_enum_values(parameter, full_path, name, contract)
            elif shape == "enum-array":
                allowed_values = query_enum_array_values(parameter, full_path, name)
            else:
                allowed_values = None
            query_parameters.append((name, shape, parameter.get("required") is True, allowed_values))
        elif parameter.get("in") == "header":
            request_headers.append((name, shape))
    response_media_types = ["application/json"]
    response_headers = []
    binary_boundary = BINARY_RESPONSE_BOUNDARIES.get(full_path)
    for status, response in (op.get("responses") or {}).items():
        if str(status) != "200":
            continue
        media_types = sorted((response.get("content") or {}).keys())
        if binary_boundary is not None:
            media_type, header_kinds = binary_boundary
            validate_binary_response(full_path, response, media_type, header_kinds)
            response_media_types = (
                [media_type] if isinstance(media_type, str) else list(media_type))
        elif media_types:
            if media_types != ["application/json"]:
                raise GenerationError(f"operation {full_path} 的 200 媒体类型未建模：{media_types}")
            response_media_types = media_types
        for header_name, header_schema in (response.get("headers") or {}).items():
            if binary_boundary is None:
                raise GenerationError(
                    f"operation {full_path} 的 200 响应头 {header_name} 未建模，拒绝静默丢掉。")
            shape = validate_response_header_schema(
                header_name,
                header_schema.get("schema") or {},
                binary_boundary[1][header_name],
                full_path)
            response_headers.append((header_name, shape))
    return {
        "routeKinds": route_kinds,
        "queryParameters": query_parameters,
        "requestMediaType": request_media_type,
        "requestHeaders": request_headers,
        "responseMediaTypes": response_media_types,
        "responseHeaders": response_headers,
    }


def render_operation_entry(entry: dict, contract: dict) -> list[str]:
    client_name = str(entry["apiClient"])
    if not client_name.endswith("Async"):
        raise GenerationError(f"operation 清单里的 apiClient 名必须以 Async 结尾（收到 {client_name}）")
    method = str(entry["method"]).upper()
    full_path = str(entry["path"])
    if not full_path.startswith("/"):
        raise GenerationError(f"operation 清单里的路径必须是绝对路径：{full_path}")
    relative = relative_to_base(full_path)
    field_name = client_name[: -len("Async")]
    metadata = operation_metadata(entry, contract)
    route_kinds = ", ".join(
        f'new("{name}", "{kind}")' for name, kind in metadata["routeKinds"])
    query_parameters = ", ".join(
        f'new("{name}", "{kind}", {str(required).lower()}'
        + (f', new string[] {{ {", ".join(json.dumps(value) for value in allowed_values)} }}'
           if allowed_values is not None else "")
        + ")"
        for name, kind, required, allowed_values in metadata["queryParameters"])
    request_headers = ", ".join(
        f'new("{name}", "{kind}")' for name, kind in metadata["requestHeaders"])
    response_headers = ", ".join(
        f'new("{name}", "{kind}")' for name, kind in metadata["responseHeaders"])
    response_media_types = ", ".join(
        json.dumps(media_type) for media_type in metadata["responseMediaTypes"])
    request_media_type = (
        "null"
        if metadata["requestMediaType"] is None
        else f'"{metadata["requestMediaType"]}"')
    return [
        f'    public static readonly ContractOperation {field_name} =',
        f'        new("{method}", "{full_path}", "{relative}",',
        f'            new ContractHeader[] {{ {route_kinds} }},',
        f'            new ContractQueryParameter[] {{ {query_parameters} }},',
        f'            new ContractHeader[] {{ {request_headers} }},',
        f'            {request_media_type},',
        f'            new string[] {{ {response_media_types} }},',
        f'            new ContractHeader[] {{ {response_headers} }});',
    ]


def generate_operations(contract: dict, operations: list[dict], contract_sha: str) -> str:
    # 逐个校验清单里的 operation 在契约里存在（失败即拒绝产出）。
    for entry in operations:
        operation_schema(contract, str(entry["method"]), str(entry["path"]))

    body: list[str] = [
        "/// <summary>",
        "/// 契约 operation 定义：客户端允许调用的全部接口。",
        "///",
        "/// 路径只能从这里取 —— 构造函数是私有的，因此**无法在别处编造一个路径**；",
        "/// 而本文件由 <c>scripts/contract/generate-csharp.py</c> 从契约快照生成、",
        "/// 并由 <c>scripts/ci/check-contract-csharp.sh</c> 在 CI 里逐字节复核。",
        "/// 需要契约里没有的接口时：不要在这里加，按 AGENTS.md「接口契约与门禁」把需求交给后端。",
        "/// </summary>",
        "public sealed record ContractHeader(string Name, string Kind);",
        "public sealed record ContractQueryParameter(string Name, string Kind, bool Required, System.Collections.Generic.IReadOnlyList<string>? AllowedValues = null);",
        "",
        "public sealed class ContractOperation",
        "{",
        "    private ContractOperation(",
        "        string httpMethod,",
        "        string pathTemplate,",
        "        string relativePath,",
        "        System.Collections.Generic.IReadOnlyList<ContractHeader> routeParameterKinds,",
        "        System.Collections.Generic.IReadOnlyList<ContractQueryParameter> queryParameters,",
        "        System.Collections.Generic.IReadOnlyList<ContractHeader> requestHeaders,",
        "        string? requestMediaType,",
        "        System.Collections.Generic.IReadOnlyList<string> responseMediaTypes,",
        "        System.Collections.Generic.IReadOnlyList<ContractHeader> responseHeaders)",
        "    {",
        "        HttpMethod = httpMethod;",
        "        PathTemplate = pathTemplate;",
        "        RelativePath = relativePath;",
        "        RouteParameters = ParseRouteParameters(pathTemplate);",
        "        RouteParameterKinds = routeParameterKinds;",
        "        QueryParameters = queryParameters;",
        "        RequestHeaders = requestHeaders;",
        "        RequestMediaType = requestMediaType;",
        "        ResponseMediaTypes = responseMediaTypes;",
        "        ResponseHeaders = responseHeaders;",
        "    }",
        "",
        "    /// <summary>HTTP 方法（契约里的方法，全大写）。</summary>",
        "    public string HttpMethod { get; }",
        "",
        "    /// <summary>契约里的完整路径（含 <c>/api/v1</c> 前缀）。</summary>",
        "    public string PathTemplate { get; }",
        "",
        "    /// <summary>相对 <c>/api/v1/</c> 基址的路径（实际请求用的就是它）。</summary>",
        "    public string RelativePath { get; }",
        "",
        "    /// <summary>路径模板里的占位符（按出现顺序）。</summary>",
        "    public System.Collections.Generic.IReadOnlyList<string> RouteParameters { get; }",
        "",
        "    /// <summary>路由参数的类型校验规则（uuid / int32 / int64 / plain-string）。</summary>",
        "    public System.Collections.Generic.IReadOnlyList<ContractHeader> RouteParameterKinds { get; }",
        "",
        "    /// <summary>契约声明的 query 参数，按契约顺序序列化；enum-array 允许重复同名参数。</summary>",
        "    public System.Collections.Generic.IReadOnlyList<ContractQueryParameter> QueryParameters { get; }",
        "",
        "    /// <summary>契约要求的必需请求 header。</summary>",
        "    public System.Collections.Generic.IReadOnlyList<ContractHeader> RequestHeaders { get; }",
        "",
        "    /// <summary>契约声明的请求体媒体类型；无请求体时为 null。</summary>",
        "    public string? RequestMediaType { get; }",
        "",
        "    /// <summary>契约声明的 200 响应媒体类型；非 JSON（如 audio/wav）由客户端按流处理。</summary>",
        "    public System.Collections.Generic.IReadOnlyList<string> ResponseMediaTypes { get; }",
        "",
        "    /// <summary>契约声明的响应 header（用于下载流的身份/完整性绑定）。</summary>",
        "    public System.Collections.Generic.IReadOnlyList<ContractHeader> ResponseHeaders { get; }",
        "",
        "    /// <summary>",
        "    /// 用路由值填充路径模板。",
        "    /// 占位符与传入的名字必须**完全一致**（多传、少传、写错名字都会抛异常），",
        "    /// 值按 RFC 3986 做转义 —— 避免把未转义的 deviceId 拼进 URL。",
        "    /// </summary>",
        "    public string Resolve(params (string Name, string Value)[] routeValues)",
        "    {",
        "        var supplied = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.Ordinal);",
        "        foreach (var (name, value) in routeValues ?? System.Array.Empty<(string, string)>())",
        "        {",
        "            if (!supplied.TryAdd(name, value))",
        "            {",
        "                throw new System.ArgumentException($\"路由值重复：{name}\", nameof(routeValues));",
        "            }",
        "        }",
        "",
        "        if (supplied.Count != RouteParameters.Count)",
        "        {",
        "            throw new System.ArgumentException(",
        "                $\"路由值数量不符：契约路径 {PathTemplate} 需要 [{string.Join(\", \", RouteParameters)}]，\" +",
        "                $\"收到 [{string.Join(\", \", supplied.Keys)}]\",",
        "                nameof(routeValues));",
        "        }",
        "",
        "        var resolved = RelativePath;",
        "        var kinds = new System.Collections.Generic.Dictionary<string, string>(System.StringComparer.Ordinal);",
        "        foreach (var kind in RouteParameterKinds)",
        "        {",
        "            kinds[kind.Name] = kind.Kind;",
        "        }",
        "",
        "        foreach (var parameter in RouteParameters)",
        "        {",
        "            if (!supplied.TryGetValue(parameter, out var value))",
        "            {",
        "                throw new System.ArgumentException(",
        "                    $\"缺少路由值 {parameter}（契约路径 {PathTemplate}）\", nameof(routeValues));",
        "            }",
        "",
        "            switch (kinds.TryGetValue(parameter, out var kind) ? kind : \"plain-string\")",
        "            {",
        "                case \"uuid\":",
        "                    if (!System.Guid.TryParse(value, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"路由值 {parameter} 不是 UUID\", nameof(routeValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"int32\":",
        "                    if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"路由值 {parameter} 不是 int32\", nameof(routeValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"int64\":",
        "                    if (!long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"路由值 {parameter} 不是 int64\", nameof(routeValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"date-time\":",
        "                    if (!System.DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"路由值 {parameter} 不是 ISO date-time\", nameof(routeValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"boolean\":",
        "                    if (!bool.TryParse(value, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"路由值 {parameter} 不是 boolean\", nameof(routeValues));",
        "                    }",
        "",
        "                    break;",
        "            }",
        "",
        "            resolved = resolved.Replace(\"{\" + parameter + \"}\", System.Uri.EscapeDataString(value), System.StringComparison.Ordinal);",
        "        }",
        "",
        "        return resolved;",
        "    }",
        "",
        "    /// <summary>",
        "    /// 按契约声明的顺序构造 query string（含前导 <c>?</c>，无参数时返回空串）。",
        "    /// 名字必须与契约完全一致；required 缺席、标量重复、未知名字或类型不符都会抛异常。",
        "    /// </summary>",
        "    public string ResolveQuery(params (string Name, string? Value)[] queryValues)",
        "    {",
        "        var supplied = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string?>>(System.StringComparer.Ordinal);",
        "        foreach (var (name, value) in queryValues ?? System.Array.Empty<(string, string?)>())",
        "        {",
        "            if (!supplied.TryGetValue(name, out var values))",
        "            {",
        "                values = new System.Collections.Generic.List<string?>();",
        "                supplied[name] = values;",
        "            }",
        "",
        "            values.Add(value);",
        "        }",
        "",
        "        foreach (var name in supplied.Keys)",
        "        {",
        "            var parameter = QueryParameters.FirstOrDefault(candidate => candidate.Name == name);",
        "            if (parameter is null)",
        "            {",
        "                throw new System.ArgumentException($\"契约未声明 Query 参数 {name}（{PathTemplate}）\", nameof(queryValues));",
        "            }",
        "",
        "            if (parameter.Kind != \"enum-array\" && supplied[name].Count > 1)",
        "            {",
        "                throw new System.ArgumentException($\"Query 值重复：{name}\", nameof(queryValues));",
        "            }",
        "        }",
        "",
        "        var parts = new System.Collections.Generic.List<string>();",
        "        foreach (var parameter in QueryParameters)",
        "        {",
        "            if (!supplied.TryGetValue(parameter.Name, out var values))",
        "            {",
        "                if (parameter.Required)",
        "                {",
        "                    throw new System.ArgumentException(",
        "                        $\"缺少必需 Query 参数 {parameter.Name}（契约路径 {PathTemplate}）\", nameof(queryValues));",
        "                }",
        "",
        "                continue;",
        "            }",
        "",
        "            if (parameter.Kind == \"enum-array\")",
        "            {",
        "                var emitted = 0;",
        "                foreach (var value in values)",
        "                {",
        "                    if (value is null)",
        "                    {",
        "                        continue;",
        "                    }",
        "",
        "                    if (parameter.AllowedValues is null || !parameter.AllowedValues.Contains(value, System.StringComparer.Ordinal))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是契约声明的枚举值\", nameof(queryValues));",
        "                    }",
        "",
        "                    parts.Add(",
        "                        System.Uri.EscapeDataString(parameter.Name) + \"=\" + System.Uri.EscapeDataString(value));",
        "                    emitted++;",
        "                }",
        "",
        "                if (emitted == 0 && parameter.Required)",
        "                {",
        "                    throw new System.ArgumentException(",
        "                        $\"必需 Query 参数 {parameter.Name} 不能为空（契约路径 {PathTemplate}）\", nameof(queryValues));",
        "                }",
        "",
        "                continue;",
        "            }",
        "",
        "            var scalarValue = values[0];",
        "            if (scalarValue is null)",
        "            {",
        "                if (parameter.Required)",
        "                {",
        "                    throw new System.ArgumentException(",
        "                        $\"必需 Query 参数 {parameter.Name} 不能为空（契约路径 {PathTemplate}）\", nameof(queryValues));",
        "                }",
        "",
        "                continue;",
        "            }",
        "",
        "            switch (parameter.Kind)",
        "            {",
        "                case \"uuid\":",
        "                    if (!System.Guid.TryParse(scalarValue, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是 UUID\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"int32\":",
        "                    if (!int.TryParse(scalarValue, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是 int32\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"int64\":",
        "                    if (!long.TryParse(scalarValue, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是 int64\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"double\":",
        "                    if (!double.TryParse(scalarValue, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是有限的 double\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"date-time\":",
        "                    if (!System.DateTimeOffset.TryParse(scalarValue, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是 ISO date-time\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"boolean\":",
        "                    if (!bool.TryParse(scalarValue, out _))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是 boolean\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "                case \"enum\":",
        "                    if (parameter.AllowedValues is null || !parameter.AllowedValues.Contains(scalarValue, System.StringComparer.Ordinal))",
        "                    {",
        "                        throw new System.ArgumentException($\"Query 参数 {parameter.Name} 不是契约声明的枚举值\", nameof(queryValues));",
        "                    }",
        "",
        "                    break;",
        "            }",
        "",
        "            parts.Add(",
        "                System.Uri.EscapeDataString(parameter.Name) + \"=\" + System.Uri.EscapeDataString(scalarValue));",
        "        }",
        "",
        "        return parts.Count == 0 ? string.Empty : \"?\" + string.Join(\"&\", parts);",
        "    }",
        "",
        "    private static System.Collections.Generic.IReadOnlyList<string> ParseRouteParameters(string pathTemplate)",
        "    {",
        "        var parameters = new System.Collections.Generic.List<string>();",
        "        var index = 0;",
        "        while (true)",
        "        {",
        "            var start = pathTemplate.IndexOf('{', index);",
        "            if (start < 0)",
        "            {",
        "                break;",
        "            }",
        "",
        "            var end = pathTemplate.IndexOf('}', start + 1);",
        "            if (end < 0)",
        "            {",
        "                throw new System.ArgumentException($\"契约路径模板的占位符没有闭合：{pathTemplate}\", nameof(pathTemplate));",
        "            }",
        "",
        "            parameters.Add(pathTemplate[(start + 1)..end]);",
        "            index = end + 1;",
        "        }",
        "",
        "        return parameters;",
        "    }",
        "",
        "    public override string ToString() => $\"{HttpMethod} {PathTemplate}\";",
        "",
    ]
    for entry in operations:
        body.extend(render_operation_entry(entry, contract))
    body.append("}")

    return "\n".join(generated_header(contract_sha) + body).rstrip("\n") + "\n"


# --------------------------------------------------------------------------- #
# 清单输出（给人看的映射表）
# --------------------------------------------------------------------------- #
def ref_name(schema) -> str:
    if not isinstance(schema, dict):
        return "-"
    ref = schema.get("$ref")
    if isinstance(ref, str):
        return ref.rsplit("/", 1)[-1]
    kind = schema.get("type")
    if kind == "array":
        return f"List<{ref_name(schema.get('items'))}>"
    if kind == "object" and isinstance(schema.get("additionalProperties"), dict):
        return f"Dictionary<string, {ref_name(schema['additionalProperties'])}>"
    if kind is None:
        return "JsonElement"
    return f"{kind}({schema.get('format')})" if schema.get("format") else str(kind)


def print_mapping(contract: dict, operations: list[dict]) -> None:
    print("| ApiClient 方法 | METHOD path | 契约请求体 | 契约 2xx payload |")
    print("| --- | --- | --- | --- |")
    for entry in operations:
        method = str(entry["method"]).upper()
        op_path = str(entry["path"])
        op = operation_schema(contract, method, op_path)
        request_schema = json_request_schema(op)
        payload = ", ".join(dict.fromkeys(
            ref_name(s) for s in success_response_schemas(op, op_path)))
        print(
            f"| `{entry['apiClient']}` | `{method} {op_path}` | "
            f"`{ref_name(request_schema) if request_schema else '-'}` | `{payload}` |"
        )


# --------------------------------------------------------------------------- #
def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="从契约快照生成 C# DTO 与 operation 定义")
    parser.add_argument("--contract", type=Path, default=DEFAULT_CONTRACT)
    parser.add_argument("--operations", type=Path, default=DEFAULT_OPERATIONS)
    parser.add_argument("--out-dir", type=Path, help="生成目录（默认写回仓内）")
    parser.add_argument("--mapping", action="store_true", help="只打印 operation → 契约类型映射表")
    args = parser.parse_args(argv)

    try:
        contract = load_contract(args.contract)
        operations = load_operations(args.operations)
        lift_inline_enums(contract, operations)
        if args.mapping:
            print_mapping(contract, operations)
            return 0
        # Git may materialize the JSON snapshot with CRLF on Windows while Linux
        # checks it out with LF. Hash the canonical LF form so refreshing on
        # either platform produces the same generated header.
        contract_sha = hashlib.sha256(
            args.contract.read_bytes().replace(b"\r\n", b"\n")).hexdigest()
        models = generate_models(contract, operations, contract_sha)
        ops = generate_operations(contract, operations, contract_sha)
    except GenerationError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1

    out_dir = args.out_dir or REPO_ROOT
    for relative, content in ((MODELS_RELATIVE_PATH, models), (OPERATIONS_RELATIVE_PATH, ops)):
        target = Path(out_dir) / relative
        target.parent.mkdir(parents=True, exist_ok=True)
        # 固定 LF：Windows 上刷新与 Linux 上 CI 复跑必须逐字节相同。
        target.write_text(content, encoding="utf-8", newline="\n")
        print(f"生成 {relative}（{len(content.encode('utf-8'))} 字节）")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
