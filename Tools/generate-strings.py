"""由 Design/strings/（catalog.json / glossary.json / locales/*.json）生成共享 C# 与 Web 文案令牌。

产物：
  - PhotoViewer/Core/Design/Strings.g.cs（共享程序集强类型 API 与嵌入语言表，四端原生壳共用）
  - PhotoViewer.Web/src/strings.g.js（Web 参考壳 ES module 镜像）

用法：
  python3 Tools/generate-strings.py          # 校验并重新生成全部产物
  python3 Tools/generate-strings.py --check  # 只校验规范、术语/标点 lint 与产物是否最新，不一致退出码 1
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
STRINGS_DIR = ROOT / "Design" / "strings"
CATALOG_PATH = STRINGS_DIR / "catalog.json"
GLOSSARY_PATH = STRINGS_DIR / "glossary.json"
LOCALES_DIR = STRINGS_DIR / "locales"
TARGET_CS = ROOT / "PhotoViewer" / "Core" / "Design" / "Strings.g.cs"
TARGET_WEB = ROOT / "PhotoViewer.Web" / "src" / "strings.g.js"

PLACEHOLDER_RE = re.compile(r"\{([A-Za-z_][A-Za-z0-9_]*)\}")
CJK_ASCII_SPACE_RE = re.compile(r"[\u4e00-\u9fff] [A-Za-z0-9%]|[A-Za-z0-9%] [\u4e00-\u9fff]")
CJK_CHAR_RE = re.compile(r"[\u4e00-\u9fff]")
STRING_LITERAL_RE = re.compile(r'"(?:\\.|[^"\\])*"|\'(?:\\.|[^\'\\])*\'|`(?:\\.|[^`\\])*`')
LOG_OR_CONTRACT_LINE_RE = re.compile(
    r"Console\.(?:WriteLine|Error)|Debug\.(?:WriteLine|Assert)|Log\.[A-Za-z]+"
    r"|Argument(?:Null|OutOfRange)?Exception|InvalidOperationException|NotSupportedException"
    r"|throw new (?:Error|TypeError|RangeError)\(|Promise\.reject\(new Error\("
)

CS_TYPE_MAP = {
    "string": "string",
    "int": "int",
}


def pascal_segment(text: str) -> str:
    return "".join(part[:1].upper() + part[1:] for part in re.split(r"[._-]+", text) if part)


def xml_escape(text: str) -> str:
    return text.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")


def cs_string(text: str) -> str:
    return json.dumps(text, ensure_ascii=False)


def lint_text(locale: str, key: str, text: str, glossary: dict) -> list[str]:
    errors: list[str] = []
    lint = glossary.get("lint") or {}
    # 剥离占位符后再做标点与中英数空格检查，避免 {param} 干扰字符边界判断
    stripped = PLACEHOLDER_RE.sub("", text)

    if lint.get("forbidThreeDotsEllipsis") and "..." in stripped:
        errors.append(f"[{locale}] {key}: 禁止使用三个半角句点 '...'，请改用全角省略号 '…'（{text}）")
    if lint.get("forbidSpaceBeforeEllipsis") and " …" in stripped:
        errors.append(f"[{locale}] {key}: 省略号 '…' 前不得留空格（{text}）")

    if locale.startswith("zh"):
        if lint.get("zhCnForbidAsciiParens") and ("(" in stripped or ")" in stripped):
            errors.append(f"[{locale}] {key}: 中文文案禁止使用半角括号，请使用全角 '（）'（{text}）")
        if lint.get("zhCnNoManualCjkAsciiSpace"):
            m = CJK_ASCII_SPACE_RE.search(stripped)
            if m:
                errors.append(
                    f"[{locale}] {key}: 中文与英数/'%' 交界处不得手写 ASCII 空格（由各平台光学间距统一处理），命中 '{m.group(0)}'（{text}）"
                )

        for rule in lint.get("forbidden") or []:
            kind = rule.get("kind", "literal")
            pattern = rule["pattern"]
            reason = rule.get("reason", "违反术语黑名单")
            if kind == "literal":
                haystack = stripped.lower() if rule.get("caseInsensitive") else stripped
                needle = pattern.lower() if rule.get("caseInsensitive") else pattern
                if needle in haystack:
                    errors.append(f"[{locale}] {key}: 命中禁用词 '{pattern}' — {reason}（{text}）")
            elif kind == "regex":
                flags = re.IGNORECASE if rule.get("caseInsensitive") else 0
                if re.search(pattern, stripped, flags):
                    errors.append(f"[{locale}] {key}: 命中禁用正则 '{pattern}' — {reason}（{text}）")
            else:
                errors.append(f"glossary.json 含未知 lint 规则类型：{kind}")

    return errors


def load_and_validate() -> tuple[dict, dict, dict[str, dict]]:
    catalog = json.loads(CATALOG_PATH.read_text(encoding="utf-8"))
    glossary = json.loads(GLOSSARY_PATH.read_text(encoding="utf-8"))

    default_locale = catalog.get("defaultLocale")
    locale_names = catalog.get("locales") or []
    entries = catalog.get("entries") or {}
    errors: list[str] = []

    if not default_locale or default_locale not in locale_names:
        errors.append("catalog.json 的 defaultLocale 必须包含在 locales 列表中")

    locale_bundles: dict[str, dict] = {}
    for locale in locale_names:
        path = LOCALES_DIR / f"{locale}.json"
        if not path.exists():
            errors.append(f"缺少语言文件：{path.relative_to(ROOT)}")
            continue
        data = json.loads(path.read_text(encoding="utf-8"))
        if data.get("locale") != locale:
            errors.append(f"{path.relative_to(ROOT)} 的 locale 字段（{data.get('locale')!r}）与文件名不匹配")
        locale_bundles[locale] = data

    for key, meta in entries.items():
        group = meta.get("group")
        if not group or not key.startswith(group + "."):
            errors.append(f"catalog.json 条目 {key} 的 group（{group!r}）必须与键名前缀一致")
        params = meta.get("params") or {}
        for pname, ptype in params.items():
            if ptype not in CS_TYPE_MAP:
                errors.append(f"catalog.json 条目 {key} 的参数 {pname} 使用了不支持的类型：{ptype}")
        plural_param = meta.get("plural")
        if plural_param is not None:
            if plural_param not in params or params[plural_param] != "int":
                errors.append(f"catalog.json 条目 {key} 的 plural 参数 {plural_param!r} 必须是 int 类型参数")

    for locale, bundle in locale_bundles.items():
        strings = bundle.get("strings") or {}
        plurals = bundle.get("plurals") or {}

        for key in strings:
            if key not in entries:
                errors.append(f"[{locale}] 存在未在 catalog.json 登记的孤立键：{key}")
            elif entries[key].get("plural") is not None:
                errors.append(f"[{locale}] 复数键 {key} 应放在 plurals 而非 strings")
        for key in plurals:
            if key not in entries:
                errors.append(f"[{locale}] plurals 中存在未登记的孤立键：{key}")
            elif entries[key].get("plural") is None:
                errors.append(f"[{locale}] 非复数键 {key} 不应放在 plurals")

        for key, meta in entries.items():
            declared_params = set((meta.get("params") or {}).keys())
            if meta.get("plural") is not None:
                forms = plurals.get(key)
                if not isinstance(forms, dict) or "other" not in forms:
                    errors.append(f"[{locale}] 复数键 {key} 缺失或不含 'other' 形态")
                    continue
                for form_name, template in forms.items():
                    if not isinstance(template, str):
                        errors.append(f"[{locale}] {key}.{form_name} 必须是字符串")
                        continue
                    used_params = set(PLACEHOLDER_RE.findall(template))
                    if used_params != declared_params:
                        errors.append(
                            f"[{locale}] {key}.{form_name} 占位符 {sorted(used_params)} 与声明参数 {sorted(declared_params)} 不一致"
                        )
                    errors.extend(lint_text(locale, f"{key}.{form_name}", template, glossary))
            else:
                if key not in strings:
                    errors.append(f"[{locale}] 缺失必填键：{key}")
                    continue
                template = strings[key]
                if not isinstance(template, str):
                    errors.append(f"[{locale}] {key} 必须是字符串")
                    continue
                used_params = set(PLACEHOLDER_RE.findall(template))
                if used_params != declared_params:
                    errors.append(
                        f"[{locale}] {key} 占位符 {sorted(used_params)} 与声明参数 {sorted(declared_params)} 不一致"
                    )
                errors.extend(lint_text(locale, key, template, glossary))

    if errors:
        for err in errors:
            print(f"ERROR: {err}", file=sys.stderr)
        raise SystemExit(1)

    return catalog, glossary, locale_bundles


def render_cs(catalog: dict, locale_bundles: dict[str, dict]) -> str:
    entries = catalog["entries"]
    default_locale = catalog["defaultLocale"]
    locale_names = catalog["locales"]

    groups: dict[str, list[tuple[str, dict]]] = {}
    for key, meta in entries.items():
        groups.setdefault(meta["group"], []).append((key, meta))

    lines = [
        "// <auto-generated>",
        "// 由 Tools/generate-strings.py 从 Design/strings/ 生成，请勿手改；修改文案请先更新 Design/strings/ 再重新生成。",
        "// </auto-generated>",
        "#nullable enable",
        "",
        "using System.Collections.Generic;",
        "using System.Globalization;",
        "",
        "namespace PhotoViewer.Core.Design;",
        "",
        "/// <summary>全局产品文案令牌（L3 唯一来源 Design/strings/ 的强类型生成入口，运行时按当前语言解析并应用平台光学间距）。</summary>",
        "public static partial class Strings",
        "{",
    ]

    for group, items in groups.items():
        class_name = pascal_segment(group)
        lines.append(f"    public static class {class_name}")
        lines.append("    {")
        seen_members: dict[str, str] = {}
        for key, meta in items:
            suffix = key[len(group) + 1 :]
            member_name = pascal_segment(suffix)
            if member_name in seen_members:
                raise ValueError(f"生成成员名冲突：{key} 与 {seen_members[member_name]} 均映射到 {class_name}.{member_name}")
            seen_members[member_name] = key

            spec = meta.get("spec")
            desc = meta.get("desc", "")
            summary = f"{key}" + (f" ({spec})" if spec else "") + (f"：{desc}" if desc else "")
            params: dict[str, str] = meta.get("params") or {}
            plural_param = meta.get("plural")

            lines.append(f"        /// <summary>{xml_escape(summary)}</summary>")
            if not params:
                lines.append(f"        public static string {member_name} => StringCatalog.Get({cs_string(key)});")
            else:
                sig = ", ".join(f"{CS_TYPE_MAP[ptype]} {pname}" for pname, ptype in params.items())
                arg_pairs = []
                for pname, ptype in params.items():
                    if ptype == "int":
                        arg_pairs.append(f"({cs_string(pname)}, {pname}.ToString(CultureInfo.InvariantCulture))")
                    else:
                        arg_pairs.append(f"({cs_string(pname)}, {pname})")
                args_text = ", ".join(arg_pairs)
                if plural_param is not None:
                    lines.append(
                        f"        public static string {member_name}({sig}) => StringCatalog.FormatPlural({cs_string(key)}, {plural_param}, {args_text});"
                    )
                else:
                    lines.append(
                        f"        public static string {member_name}({sig}) => StringCatalog.Format({cs_string(key)}, {args_text});"
                    )
        lines.append("    }")
        lines.append("")

    if lines[-1] == "":
        lines.pop()
    lines.append("}")
    lines.append("")

    # 嵌入只读语言表（支持 AOT / 单文件发布，零运行时文件 I/O）
    lines.extend([
        "internal static class GeneratedStringTables",
        "{",
        f"    internal const string DefaultLocale = {cs_string(default_locale)};",
        "",
        "    internal static readonly IReadOnlyList<string> SupportedLocales = new[]",
        "    {",
    ])
    for locale in locale_names:
        lines.append(f"        {cs_string(locale)},")
    lines.extend([
        "    };",
        "",
        "    internal static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Locales =",
        "        new Dictionary<string, IReadOnlyDictionary<string, string>>(System.StringComparer.OrdinalIgnoreCase)",
        "        {",
    ])
    for locale in locale_names:
        strings = locale_bundles[locale].get("strings") or {}
        lines.append(f"            [{cs_string(locale)}] = new Dictionary<string, string>(System.StringComparer.Ordinal)")
        lines.append("            {")
        for key in sorted(strings.keys()):
            lines.append(f"                [{cs_string(key)}] = {cs_string(strings[key])},")
        lines.append("            },")
    lines.extend([
        "        };",
        "",
        "    internal static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>> Plurals =",
        "        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>>(System.StringComparer.OrdinalIgnoreCase)",
        "        {",
    ])
    for locale in locale_names:
        plurals = locale_bundles[locale].get("plurals") or {}
        lines.append(
            f"            [{cs_string(locale)}] = new Dictionary<string, IReadOnlyDictionary<string, string>>(System.StringComparer.Ordinal)"
        )
        lines.append("            {")
        for key in sorted(plurals.keys()):
            forms = plurals[key]
            lines.append(f"                [{cs_string(key)}] = new Dictionary<string, string>(System.StringComparer.Ordinal)")
            lines.append("                {")
            for form_name in sorted(forms.keys()):
                lines.append(f"                    [{cs_string(form_name)}] = {cs_string(forms[form_name])},")
            lines.append("                },")
        lines.append("            },")
    lines.extend([
        "        };",
        "}",
        "",
    ])
    return "\n".join(lines)


def render_web(catalog: dict, locale_bundles: dict[str, dict]) -> str:
    default_locale = catalog["defaultLocale"]
    locale_names = catalog["locales"]

    lines = [
        "// <auto-generated>",
        "// 由 Tools/generate-strings.py 从 Design/strings/ 生成，请勿手改；修改文案请先更新 Design/strings/ 再重新生成。",
        "// </auto-generated>",
        f"export const defaultLocale = {json.dumps(default_locale)};",
        f"export const supportedLocales = Object.freeze({json.dumps(locale_names)});",
        "export const locales = Object.freeze({",
    ]
    for locale in locale_names:
        strings = locale_bundles[locale].get("strings") or {}
        lines.append(f"    {json.dumps(locale)}: Object.freeze({{")
        for key in sorted(strings.keys()):
            lines.append(f"        {json.dumps(key)}: {json.dumps(strings[key], ensure_ascii=False)},")
        lines.append("    }),")
    lines.append("});")

    lines.append("export const plurals = Object.freeze({")
    for locale in locale_names:
        plurals = locale_bundles[locale].get("plurals") or {}
        lines.append(f"    {json.dumps(locale)}: Object.freeze({{")
        for key in sorted(plurals.keys()):
            forms = plurals[key]
            lines.append(f"        {json.dumps(key)}: Object.freeze({{")
            for form_name in sorted(forms.keys()):
                lines.append(f"            {json.dumps(form_name)}: {json.dumps(forms[form_name], ensure_ascii=False)},")
            lines.append("        }),")
        lines.append("    }),")
    lines.append("});")

    lines.extend([
        "",
        "let activeLocale = defaultLocale;",
        "",
        "function resolveLocale(locale) {",
        "    if (locale && Object.prototype.hasOwnProperty.call(locales, locale)) return locale;",
        "    if (locale) {",
        "        const base = String(locale).split('-')[0].toLowerCase();",
        "        const match = supportedLocales.find((l) => l.toLowerCase() === base || l.toLowerCase().startsWith(base + '-'));",
        "        if (match) return match;",
        "    }",
        "    return defaultLocale;",
        "}",
        "",
        "export function normalizeLocalePreference(preference) {",
        "    if (!preference || String(preference).toLowerCase() === 'system') return 'system';",
        "    const requested = String(preference);",
        "    if (Object.prototype.hasOwnProperty.call(locales, requested)) return requested;",
        "    const base = requested.split('-')[0].toLowerCase();",
        "    return supportedLocales.find((l) => l.toLowerCase() === base || l.toLowerCase().startsWith(base + '-')) || 'system';",
        "}",
        "",
        "export function setLocalePreference(preference, systemLocale = globalThis.navigator?.language) {",
        "    const normalized = normalizeLocalePreference(preference);",
        "    activeLocale = resolveLocale(normalized === 'system' ? systemLocale : normalized);",
        "    return activeLocale;",
        "}",
        "",
        "export function getActiveLocale() {",
        "    return activeLocale;",
        "}",
        "",
        "function applyParams(template, params) {",
        "    if (!params) return template;",
        "    return template.replace(/\\{([A-Za-z_][A-Za-z0-9_]*)\\}/g, (m, name) =>",
        "        Object.prototype.hasOwnProperty.call(params, name) ? String(params[name]) : m);",
        "}",
        "",
        "export function getString(key, locale = activeLocale) {",
        "    const resolved = resolveLocale(locale);",
        "    const table = locales[resolved];",
        "    if (table && Object.prototype.hasOwnProperty.call(table, key)) return table[key];",
        "    const fallback = locales[defaultLocale];",
        "    if (fallback && Object.prototype.hasOwnProperty.call(fallback, key)) return fallback[key];",
        "    throw new Error(`未定义文案令牌：${key}`);",
        "}",
        "",
        "export function formatString(key, params = {}, locale = activeLocale) {",
        "    return applyParams(getString(key, locale), params);",
        "}",
        "",
        "export function formatPlural(key, count, params = {}, locale = activeLocale) {",
        "    const resolved = resolveLocale(locale);",
        "    const table = plurals[resolved] || plurals[defaultLocale];",
        "    const entry = (table && table[key]) || (plurals[defaultLocale] && plurals[defaultLocale][key]);",
        "    if (!entry) throw new Error(`未定义复数文案令牌：${key}`);",
        "    const form = (!resolved.startsWith('zh') && count === 1 && entry.one) ? entry.one : entry.other;",
        "    return applyParams(form, { count, ...params });",
        "}",
        "",
        "export function formatFailure(actionKey, target, reason = '', advice = '', locale = activeLocale) {",
        "    const action = getString(actionKey, locale);",
        "    const subject = target && String(target).trim() ? String(target).trim() : getString('status.unnamedTarget', locale);",
        "    const detail = reason ? String(reason).trim() : '';",
        "    const extra = advice ? String(advice).trim() : '';",
        "    if (detail && extra) return formatString('pattern.failure.targetReasonAdvice', { action, target: subject, reason: detail, advice: extra }, locale);",
        "    if (detail) return formatString('pattern.failure.targetReason', { action, target: subject, reason: detail }, locale);",
        "    if (extra) return formatString('pattern.failure.targetAdvice', { action, target: subject, advice: extra }, locale);",
        "    return formatString('pattern.failure.target', { action, target: subject }, locale);",
        "}",
        "",
        "export function formatDecodeDetail(target, reason = '', advice = '', locale = activeLocale) {",
        "    const subject = target && String(target).trim() ? String(target).trim() : getString('status.unnamedTarget', locale);",
        "    const detail = reason ? String(reason).trim() : '';",
        "    const extra = advice ? String(advice).trim() : '';",
        "    if (detail && extra) return formatString('pattern.detail.targetReasonAdvice', { target: subject, reason: detail, advice: extra }, locale);",
        "    if (detail) return formatString('pattern.detail.targetReason', { target: subject, reason: detail }, locale);",
        "    if (extra) return formatString('pattern.detail.targetAdvice', { target: subject, advice: extra }, locale);",
        "    return subject;",
        "}",
        "",
    ])
    return "\n".join(lines)


def strip_comments_preserving_lines(source: str) -> list[str]:
    """剥离 // 与 /* */ 注释但保持行号不变，便于定位硬编码中文 UI 字面量。"""
    out: list[str] = []
    i = 0
    n = len(source)
    in_block = False
    in_quote: str | None = None
    while i < n:
        ch = source[i]
        nxt = source[i + 1] if i + 1 < n else ""
        if in_block:
            if ch == "*" and nxt == "/":
                in_block = False
                i += 2
            else:
                if ch == "\n":
                    out.append("\n")
                i += 1
            continue
        if in_quote:
            out.append(ch)
            if ch == "\\" and i + 1 < n:
                out.append(nxt)
                i += 2
                continue
            if ch == in_quote:
                in_quote = None
            i += 1
            continue
        if ch == "/" and nxt == "/":
            while i < n and source[i] != "\n":
                i += 1
            continue
        if ch == "/" and nxt == "*":
            in_block = True
            i += 2
            continue
        if ch in ('"', "'", "`"):
            in_quote = ch
            out.append(ch)
            i += 1
            continue
        out.append(ch)
        i += 1
    return "".join(out).splitlines()


def audit_guarded_files(catalog: dict) -> list[str]:
    """扫描已收口模块，阻止新增硬编码中文 UI 文案回流（跳过注释、日志与内部开发契约异常）。"""
    errors: list[str] = []
    for rel in catalog.get("guardedFiles") or []:
        path = ROOT / rel
        if not path.exists():
            errors.append(f"guardedFiles 登记文件不存在：{rel}")
            continue
        lines = strip_comments_preserving_lines(path.read_text(encoding="utf-8"))
        for lineno, line in enumerate(lines, start=1):
            if LOG_OR_CONTRACT_LINE_RE.search(line):
                continue
            for m in STRING_LITERAL_RE.finditer(line):
                lit = m.group(0)
                if CJK_CHAR_RE.search(lit):
                    errors.append(
                        f"防回流门禁命中硬编码中文：{rel}:{lineno} → {lit}（请改用 Design/strings/ 文案令牌）"
                    )
    return errors


def main() -> int:
    parser = argparse.ArgumentParser(description="从 Design/strings/ 生成并校验多端文案令牌")
    parser.add_argument("--check", action="store_true", help="只校验规范、lint 与生成产物是否最新")
    args = parser.parse_args()

    catalog, _glossary, locale_bundles = load_and_validate()
    guard_errors = audit_guarded_files(catalog)
    if guard_errors:
        for err in guard_errors:
            print(f"ERROR: {err}", file=sys.stderr)
        return 1
    cs_output = render_cs(catalog, locale_bundles)
    web_output = render_web(catalog, locale_bundles)

    if args.check:
        stale = []
        if (TARGET_CS.read_text(encoding="utf-8") if TARGET_CS.exists() else "") != cs_output:
            stale.append(str(TARGET_CS.relative_to(ROOT)))
        if (TARGET_WEB.read_text(encoding="utf-8") if TARGET_WEB.exists() else "") != web_output:
            stale.append(str(TARGET_WEB.relative_to(ROOT)))
        if stale:
            print(
                "以下文案生成文件与 Design/strings/ 不一致，请运行 python3 Tools/generate-strings.py："
                + "、".join(stale),
                file=sys.stderr,
            )
            return 1
        guarded_count = len(catalog.get("guardedFiles") or [])
        print(
            f"Strings.g.cs 与 Web strings.g.js 已是最新（{len(catalog['entries'])} 条令牌，{len(catalog['locales'])} 种语言，lint 与 {guarded_count} 个受护文件防回流检查通过）"
        )
        return 0

    TARGET_CS.parent.mkdir(parents=True, exist_ok=True)
    TARGET_CS.write_text(cs_output, encoding="utf-8")
    TARGET_WEB.parent.mkdir(parents=True, exist_ok=True)
    TARGET_WEB.write_text(web_output, encoding="utf-8")
    print(f"已生成 {TARGET_CS.relative_to(ROOT)}（{len(catalog['entries'])} 条令牌）")
    print(f"已生成 {TARGET_WEB.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
