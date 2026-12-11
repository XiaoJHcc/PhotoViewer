#!/usr/bin/env python3
"""由 Assets/ 下的透明版与有色背景版源图生成四端应用图标。"""

from __future__ import annotations

import argparse
import io
from pathlib import Path

try:
    from PIL import Image
except ImportError as error:
    raise SystemExit("应用图标生成需要 Pillow：python3 -m pip install Pillow") from error

ROOT = Path(__file__).resolve().parent.parent
TRANSPARENT_SOURCE = ROOT / "Assets/icon-transparent.png"
BACKGROUND_SOURCE = ROOT / "Assets/icon-background.png"
WINDOWS_ICO = ROOT / "PhotoViewer/Assets/icon.ico"
ANDROID_PNG = ROOT / "PhotoViewer.Android/Icon.png"
MAC_ICNS = ROOT / "PhotoViewer.Mac/icon.icns"
IOS_PNG = ROOT / "PhotoViewer.iOS/Resources/Assets.xcassets/AppIcon.appiconset/icon-1024.png"
MSIX_ASSETS = ROOT / "PhotoViewer.Windows/Msix/Assets"
SOURCE_SIZE = (1024, 1024)
ICO_SIZES = [(size, size) for size in (16, 24, 32, 48, 64, 128, 256)]
MSIX_SIZES = {
    "StoreLogo.png": (50, 50),
    "Square44x44Logo.png": (44, 44),
    "Square71x71Logo.png": (71, 71),
    "Square150x150Logo.png": (150, 150),
}


def read_source(path: Path) -> Image.Image:
    if not path.is_file():
        raise ValueError(f"缺少应用图标源图：{path.relative_to(ROOT).as_posix()}")
    with Image.open(path) as image:
        image.load()
        if image.format != "PNG":
            raise ValueError(f"应用图标源图必须是 PNG：{path}")
        if image.width != image.height or image.width < SOURCE_SIZE[0]:
            raise ValueError(f"应用图标源图必须是至少 1024×1024 的正方形：{path}")
        rgba = image.convert("RGBA")
    return rgba.resize(SOURCE_SIZE, Image.Resampling.LANCZOS) if rgba.size != SOURCE_SIZE else rgba


def resized(image: Image.Image, size: tuple[int, int]) -> Image.Image:
    return image.resize(size, Image.Resampling.LANCZOS)


def png_bytes(image: Image.Image) -> bytes:
    output = io.BytesIO()
    image.save(output, format="PNG")
    return output.getvalue()


def ico_bytes(image: Image.Image) -> bytes:
    output = io.BytesIO()
    image.save(output, format="ICO", sizes=ICO_SIZES)
    return output.getvalue()


def icns_bytes(image: Image.Image) -> bytes:
    output = io.BytesIO()
    image.save(output, format="ICNS")
    return output.getvalue()


def build_assets(transparent: Image.Image, background: Image.Image) -> dict[Path, bytes]:
    if transparent.getchannel("A").getextrema()[0] == 255:
        raise ValueError("透明版源图没有透明像素：Assets/icon-transparent.png")

    assets = {
        WINDOWS_ICO: ico_bytes(transparent),
        ANDROID_PNG: png_bytes(transparent),
        MAC_ICNS: icns_bytes(transparent),
        IOS_PNG: png_bytes(background.convert("RGB")),
    }
    for filename, size in MSIX_SIZES.items():
        assets[MSIX_ASSETS / filename] = png_bytes(resized(transparent, size))

    wide = Image.new("RGBA", (310, 150), (0, 0, 0, 0))
    wide_icon = resized(transparent, (150, 150))
    wide.paste(wide_icon, ((wide.width - wide_icon.width) // 2, 0), wide_icon)
    assets[MSIX_ASSETS / "Wide310x150Logo.png"] = png_bytes(wide)
    return assets


def write_if_changed(path: Path, content: bytes) -> bool:
    if path.exists() and path.read_bytes() == content:
        return False
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(content)
    return True


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="只校验生成物是否与源图一致，不写文件")
    args = parser.parse_args()

    try:
        assets = build_assets(read_source(TRANSPARENT_SOURCE), read_source(BACKGROUND_SOURCE))
    except (OSError, ValueError) as error:
        parser.exit(1, f"FAIL: {error}\n")

    if args.check:
        stale = [path for path, content in assets.items() if not path.is_file() or path.read_bytes() != content]
        if stale:
            for path in stale:
                print(f"STALE: {path.relative_to(ROOT).as_posix()}")
            print("应用图标产物不是最新，请运行 python3 Tools/generate-app-icons.py")
            return 1
        print(f"PASS: {len(assets)} 份应用图标产物与源图一致")
        return 0

    changed = [path for path, content in assets.items() if write_if_changed(path, content)]
    for path in changed:
        print(f"生成：{path.relative_to(ROOT).as_posix()}")
    print(f"应用图标已更新：{len(changed)} 份变化，{len(assets) - len(changed)} 份已是最新")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
