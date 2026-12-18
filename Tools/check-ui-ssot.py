#!/usr/bin/env python3
"""主屏 UI 单一信源（SSOT）与工程卫生静态门禁。

检查项：
  - token-schema        tokens.json 元数据完整（spec/desc/unit）、无冗余平台覆写、令牌域已在 Design/README.md 登记
  - token-dead          tokens.json 无全仓零生产引用的死令牌
  - platforms-table     Design/platforms.md「令牌层平台差异」表与 tokens.json 的 platforms 字段一一对应
  - doc-token-refs      Design/**/*.md 中反引号令牌引用均存在于 Design/tokens.json 或 Design/icons.json
  - doc-inline-values   Design 规范正文不附写令牌具体数值（严格单一信源，校准锚点表除外）
  - hygiene-stage-labels 规范正文与主屏生产代码注释无历史阶段标号与退役框架残留

用法：
  python3 Tools/check-ui-ssot.py                  # 运行全部检查并列出明细
  python3 Tools/check-ui-ssot.py --summary        # 汇总各项计数与示例
  python3 Tools/check-ui-ssot.py --only a,b       # 仅运行指定检查项
  python3 Tools/check-ui-ssot.py --self-test      # 运行内置合成夹具自测
"""

from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
TOKENS_PATH = ROOT / "Design" / "tokens.json"
ICONS_PATH = ROOT / "Design" / "icons.json"
DESIGN_README_PATH = ROOT / "Design" / "README.md"
PLATFORMS_PATH = ROOT / "Design" / "platforms.md"
DESIGN_DIR = ROOT / "Design"

PLATFORM_SUFFIX = {
    "windows": "Windows",
    "macos": "Mac",
    "ios": "IOS",
    "android": "Android",
    "web": "Web",
}
PLATFORM_ALIAS_TO_TOKEN = {
    "win": "windows",
    "windows": "windows",
    "mac": "macos",
    "macos": "macos",
    "ios": "ios",
    "android": "android",
    "web": "web",
}

ALL_CHECKS = (
    "token-schema",
    "token-dead",
    "platforms-table",
    "doc-token-refs",
    "doc-inline-values",
    "hygiene-stage-labels",
)

INLINE_TOKEN_VALUE_RE = re.compile(
    r"`([a-z][a-z0-9]*(?:\.[a-zA-Z0-9]+)+)(?:@(?:win|windows|mac|macos|ios|android|web))?`"
    r"\s*[（(]\s*(?:现\s*)?(?:[+-]?\d+(?:\.\d+)?|#[0-9A-Fa-f]{6,8})\s*(?:pt|dp|sp|px|ms|s|%|×)?(?:\s*点)?\s*[）)]"
)
BACKTICK_TOKEN_RE = re.compile(r"`([a-z][a-z0-9]*(?:\.[a-zA-Z0-9_.*@]+))`")
STAGE_LABEL_RE = re.compile(
    r"(?:\b(?:P[0-6]-M\d+[a-z]?|W-M\d+|Phase\s*\d|Avalonia)\b|[（(]\s*[AI][1-6]\s*[）),，]|阶段\s*0|旧壳)"
)
FILE_EXT_SUFFIXES = (
    ".cs", ".js", ".mjs", ".css", ".md", ".json", ".py", ".txt", ".ico", ".png",
    ".xmp", ".db", ".arw", ".heic", ".jpg", ".jpeg", ".exe", ".dmg", ".apk", ".xml", ".ttf",
)


def pascal(name: str) -> str:
    return "".join(part[:1].upper() + part[1:] for part in name.split("."))


def parse_registered_domains(readme_text: str) -> set[str]:
    for line in readme_text.splitlines():
        if "令牌名" in line and "域：" in line:
            part = line.split("域：", 1)[1]
            # 截断到句号前，仅取域列表内的反引号项
            part = part.split("。", 1)[0]
            return set(re.findall(r"`([a-z][a-z0-9]*)`", part))
    return set()


def check_token_schema(raw_tokens: dict, readme_text: str) -> list[str]:
    errors: list[str] = []
    declared_units = set((raw_tokens.get("units") or {}).keys())
    registered_domains = parse_registered_domains(readme_text)
    tokens = raw_tokens.get("tokens") or {}

    unregistered: set[str] = set()
    for name, body in sorted(tokens.items()):
        if not isinstance(body, dict):
            errors.append(f"tokens.json:{name}: 令牌体必须是对象")
            continue
        domain = name.split(".", 1)[0]
        if registered_domains and domain not in registered_domains:
            unregistered.add(domain)
        if not body.get("desc"):
            errors.append(f"tokens.json:{name}: 缺少 desc")
        if not body.get("spec"):
            errors.append(f"tokens.json:{name}: 缺少 spec")
        if "value" in body and body["value"] is not None:
            unit = body.get("unit")
            if not unit:
                errors.append(f"tokens.json:{name}: 缺少 unit")
            elif declared_units and unit not in declared_units:
                errors.append(f"tokens.json:{name}: 未知 unit={unit!r}（未在顶层 units 声明）")
        for platform, override in sorted((body.get("platforms") or {}).items()):
            if platform not in PLATFORM_SUFFIX:
                errors.append(f"tokens.json:{name}: 未知平台键 {platform!r}")
            elif "value" in body and override == body["value"]:
                errors.append(f"tokens.json:{name}@{platform}: 冗余平台覆写（与基准值 {override!r} 相同）")
    for domain in sorted(unregistered):
        errors.append(f"Design/README.md: 令牌域 `{domain}` 未在令牌域列表登记")
    return errors


def _iter_prod_files(root: Path) -> tuple[list[Path], list[Path]]:
    cs_files: list[Path] = []
    web_files: list[Path] = []
    for path in sorted(root.rglob("*.cs")):
        rel = path.relative_to(root).as_posix()
        if (
            "/obj/" in rel
            or "/bin/" in rel
            or rel.startswith("Training/")
            or rel.startswith("Tools/")
            or rel.startswith("artifacts/")
            or rel.endswith("DesignTokens.g.cs")
            or any(tag in path.name for tag in ("Acceptance", "Check", "Probe"))
        ):
            continue
        cs_files.append(path)
    web_src = root / "PhotoViewer.Web" / "src"
    if web_src.exists():
        for path in sorted(web_src.rglob("*")):
            if not path.is_file():
                continue
            rel = path.relative_to(root).as_posix()
            if "/checks/" in rel or path.name == "tokens.g.js":
                continue
            if path.suffix in (".js", ".mjs", ".css", ".html"):
                web_files.append(path)
    return cs_files, web_files


def check_token_dead(raw_tokens: dict, cs_text: str, web_text: str) -> list[str]:
    errors: list[str] = []
    tokens = raw_tokens.get("tokens") or {}
    cs_idents = set(re.findall(r"\b[A-Za-z_][A-Za-z0-9_]*\b", cs_text))
    web_strings = set(re.findall(r"""['"]([a-z][a-z0-9]*(?:\.[a-zA-Z0-9]+)+)['"]""", web_text))
    web_css_vars = set(re.findall(r"--pv-[a-zA-Z0-9-]+", web_text))
    for name, body in sorted(tokens.items()):
        if not isinstance(body, dict) or "value" not in body or body["value"] is None or body.get("runtime") is False:
            continue
        cs_sym = pascal(name)
        used = cs_sym in cs_idents
        if not used:
            for platform, oval in (body.get("platforms") or {}).items():
                if isinstance(oval, str) and not oval.startswith("#"):
                    continue
                suffix = PLATFORM_SUFFIX.get(platform)
                if suffix and (cs_sym + suffix) in cs_idents:
                    used = True
                    break
        if not used:
            css_var = "--pv-" + name.replace(".", "-")
            if name in web_strings or css_var in web_css_vars:
                used = True
        if not used:
            errors.append(f"tokens.json:{name}: 生产代码零引用（val={body['value']!r}）")
    return errors


def parse_platforms_token_table(platforms_text: str) -> set[tuple[str, str]]:
    entries: set[tuple[str, str]] = set()
    in_section = False
    for line in platforms_text.splitlines():
        if line.startswith("## 令牌层平台差异"):
            in_section = True
            continue
        if in_section and line.startswith("## "):
            break
        if not in_section or not line.startswith("|"):
            continue
        cells = [cell.strip() for cell in line.strip().strip("|").split("|")]
        if len(cells) < 2 or cells[0] in ("令牌", "---") or cells[0].startswith("---"):
            continue
        tok_match = re.search(r"`([a-z][a-z0-9]*(?:\.[a-zA-Z0-9]+)+)`", cells[0])
        if not tok_match:
            continue
        token = tok_match.group(1)
        for plat_raw in re.findall(r"`(win|windows|mac|macos|ios|android|web)`", cells[1]):
            entries.add((token, PLATFORM_ALIAS_TO_TOKEN[plat_raw]))
    return entries


def check_platforms_table(raw_tokens: dict, platforms_text: str) -> list[str]:
    errors: list[str] = []
    expected: set[tuple[str, str]] = set()
    for name, body in (raw_tokens.get("tokens") or {}).items():
        if not isinstance(body, dict):
            continue
        for platform in (body.get("platforms") or {}):
            expected.add((name, platform))
    documented = parse_platforms_token_table(platforms_text)
    for token, platform in sorted(expected - documented):
        errors.append(f"Design/platforms.md: 令牌层平台差异表遗漏 `{token}`@{platform}")
    for token, platform in sorted(documented - expected):
        errors.append(f"Design/platforms.md: 令牌层平台差异表含已不存在项 `{token}`@{platform}")
    return errors


def _iter_design_docs(root: Path) -> list[Path]:
    design_dir = root / "Design"
    docs: list[Path] = []
    if not design_dir.exists():
        return docs
    for path in sorted(design_dir.rglob("*.md")):
        rel = path.relative_to(root).as_posix()
        if "Design/baseline/" in rel or "Design/backend/" in rel or path.name == "status.md":
            continue
        docs.append(path)
    return docs


def check_doc_token_refs(
    raw_tokens: dict,
    raw_icons: dict,
    docs: list[tuple[str, str]],
) -> list[str]:
    errors: list[str] = []
    tokens = set((raw_tokens.get("tokens") or {}).keys())
    icons = {entry["id"] for entry in (raw_icons.get("icons") or []) if isinstance(entry, dict) and "id" in entry}
    domains = {t.split(".", 1)[0] for t in tokens}
    for rel, text in docs:
        for lineno, line in enumerate(text.splitlines(), 1):
            for m in BACKTICK_TOKEN_RE.finditer(line):
                ref = m.group(1)
                base = ref.split("@", 1)[0]
                if "*" in base or base.lower().endswith(FILE_EXT_SUFFIXES):
                    continue
                domain = base.split(".", 1)[0]
                if domain not in domains:
                    continue
                if base not in tokens and base not in icons:
                    errors.append(f"{rel}:{lineno}: 引用了不存在的令牌 `{ref}`")
    return errors


def check_doc_inline_values(raw_tokens: dict, docs: list[tuple[str, str]]) -> list[str]:
    errors: list[str] = []
    tokens = set((raw_tokens.get("tokens") or {}).keys())
    for rel, text in docs:
        if rel.endswith("Design/README.md") or rel.endswith("Design/architecture.md"):
            continue
        in_calibration_table = False
        for lineno, line in enumerate(text.splitlines(), 1):
            if "校准锚点" in line:
                in_calibration_table = True
            elif in_calibration_table and line.startswith("#"):
                in_calibration_table = False
            if in_calibration_table:
                continue
            for m in INLINE_TOKEN_VALUE_RE.finditer(line):
                tok = m.group(1)
                if tok in tokens:
                    errors.append(f"{rel}:{lineno}: 规范正文附写了令牌具体数值 {m.group(0)}")
    return errors


def check_hygiene_stage_labels(
    docs: list[tuple[str, str]],
    code_sources: list[tuple[str, str]],
) -> list[str]:
    errors: list[str] = []
    for rel, text in docs:
        if rel.endswith("Design/README.md") or rel.endswith("Design/architecture.md"):
            continue
        for lineno, line in enumerate(text.splitlines(), 1):
            m = STAGE_LABEL_RE.search(line)
            if m:
                errors.append(f"{rel}:{lineno}: 规范正文残留历史标号/术语 {m.group(0)!r}")
    for rel, text in code_sources:
        for lineno, line in enumerate(text.splitlines(), 1):
            stripped = line.strip()
            if not (stripped.startswith("//") or stripped.startswith("/*") or stripped.startswith("*")):
                continue
            m = STAGE_LABEL_RE.search(stripped)
            if m:
                errors.append(f"{rel}:{lineno}: 生产代码注释残留历史标号/术语 {m.group(0)!r}")
    return errors


def run_self_test() -> int:
    sample_readme = "令牌名：域：`shell` `film`。"
    good_tokens = {
        "units": {"pt": "逻辑点", "color": "颜色"},
        "tokens": {
            "film.card.width": {"value": 90, "unit": "pt", "spec": "FILM-05", "desc": "宽", "platforms": {"android": 88}},
            "shell.divider": {"value": 1, "unit": "pt", "spec": "SHELL-01", "desc": "分隔线"},
        },
    }
    bad_tokens = {
        "units": {"pt": "逻辑点"},
        "tokens": {
            "menu.item": {"value": 10, "unit": "badunit", "desc": "缺 spec", "platforms": {"macos": 10}},
        },
    }
    good_icons = {"icons": [{"id": "rating.warning"}]}
    good_platforms = "## 令牌层平台差异\n| 令牌 | 平台值 | 说明 |\n|---|---|---|\n| `film.card.width` | `android` 88 | test |\n## next\n"
    bad_platforms = "## 令牌层平台差异\n| 令牌 | 平台值 | 说明 |\n|---|---|---|\n| `shell.divider` | `win` 2 | stale |\n"

    assert check_token_schema(good_tokens, sample_readme) == []
    assert len(check_token_schema(bad_tokens, sample_readme)) >= 4

    assert check_token_dead(good_tokens, "DesignTokens.FilmCardWidth DesignTokens.ShellDivider", "") == []
    assert len(check_token_dead(good_tokens, "DesignTokens.FilmCardWidth", "")) == 1

    assert check_platforms_table(good_tokens, good_platforms) == []
    assert len(check_platforms_table(good_tokens, bad_platforms)) == 2

    assert check_doc_token_refs(good_tokens, good_icons, [("Design/spec/a.md", "`film.card.width` `rating.warning`")]) == []
    assert len(check_doc_token_refs(good_tokens, good_icons, [("Design/spec/a.md", "`film.card.missing`")])) == 1

    assert check_doc_inline_values(good_tokens, [("Design/spec/a.md", "宽度取 `film.card.width`。")]) == []
    assert len(check_doc_inline_values(good_tokens, [("Design/spec/a.md", "宽度取 `film.card.width`（90）。")])) == 1

    assert check_hygiene_stage_labels([("Design/spec/a.md", "正常规则")], [("a.cs", "// FILM-05: 正常说明")]) == []
    assert len(check_hygiene_stage_labels([("Design/spec/a.md", "阶段 W-M5")], [("a.cs", "// 卡片（A3）")])) == 2

    print("PASS check-ui-ssot --self-test（6 项门禁正反例全部通过）")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="PhotoViewer 主屏 UI 单一信源静态门禁")
    parser.add_argument("--self-test", action="store_true", help="运行内置自测")
    parser.add_argument("--summary", action="store_true", help="只输出各项计数与少量示例")
    parser.add_argument("--only", help="逗号分隔的检查项子集：" + ",".join(ALL_CHECKS))
    args = parser.parse_args()

    if args.self_test:
        return run_self_test()

    selected = ALL_CHECKS if not args.only else tuple(x.strip() for x in args.only.split(",") if x.strip())
    unknown = [c for c in selected if c not in ALL_CHECKS]
    if unknown:
        print(f"未知检查项：{', '.join(unknown)}", file=sys.stderr)
        return 2

    raw_tokens = json.loads(TOKENS_PATH.read_text(encoding="utf-8"))
    raw_icons = json.loads(ICONS_PATH.read_text(encoding="utf-8"))
    readme_text = DESIGN_README_PATH.read_text(encoding="utf-8")
    platforms_text = PLATFORMS_PATH.read_text(encoding="utf-8")
    docs = [(p.relative_to(ROOT).as_posix(), p.read_text(encoding="utf-8")) for p in _iter_design_docs(ROOT)]
    cs_files, web_files = _iter_prod_files(ROOT)
    cs_sources = [(p.relative_to(ROOT).as_posix(), p.read_text(encoding="utf-8", errors="ignore")) for p in cs_files]
    web_sources = [(p.relative_to(ROOT).as_posix(), p.read_text(encoding="utf-8", errors="ignore")) for p in web_files]
    cs_text = "\n".join(text for _, text in cs_sources)
    web_text = "\n".join(text for _, text in web_sources)

    runners = {
        "token-schema": lambda: check_token_schema(raw_tokens, readme_text),
        "token-dead": lambda: check_token_dead(raw_tokens, cs_text, web_text),
        "platforms-table": lambda: check_platforms_table(raw_tokens, platforms_text),
        "doc-token-refs": lambda: check_doc_token_refs(raw_tokens, raw_icons, docs),
        "doc-inline-values": lambda: check_doc_inline_values(raw_tokens, docs),
        "hygiene-stage-labels": lambda: check_hygiene_stage_labels(docs, cs_sources + web_sources),
    }

    total_errors = 0
    for name in selected:
        errs = runners[name]()
        total_errors += len(errs)
        status = "PASS" if not errs else f"FAIL ({len(errs)})"
        print(f"[{status}] {name}")
        limit = 8 if args.summary else len(errs)
        for item in errs[:limit]:
            print(f"  - {item}")
        if args.summary and len(errs) > limit:
            print(f"  ... ({len(errs) - limit} more)")

    if total_errors == 0:
        print("ALL PASS: 主屏 UI 单一信源门禁全绿")
        return 0
    print(f"TOTAL VIOLATIONS: {total_errors}", file=sys.stderr)
    return 1


if __name__ == "__main__":
    sys.exit(main())
