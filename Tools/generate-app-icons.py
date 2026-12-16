#!/usr/bin/env python3
"""由 Assets/ 下的透明前景图与纯背景图层生成四端应用图标。"""

from __future__ import annotations

import argparse
import io
import json
from pathlib import Path

try:
    from PIL import Image, ImageCms, PngImagePlugin
except ImportError as error:
    raise SystemExit("应用图标生成需要 Pillow：python3 -m pip install Pillow") from error

ROOT = Path(__file__).resolve().parent.parent
TRANSPARENT_SOURCE = ROOT / "Assets/icon-transparent.png"
BACKGROUND_SOURCE = ROOT / "Assets/icon-background.png"
WINDOWS_ICO = ROOT / "PhotoViewer/Assets/icon.ico"
ANDROID_RESOURCES = ROOT / "PhotoViewer.Android/Resources"
APPLE_APP_ICON_DIR = ROOT / "PhotoViewer.Apple/AppIcon.icon"
MSIX_ASSETS = ROOT / "PhotoViewer.Windows/Msix/Assets"
FOREGROUND_MIN_SIZE = 1024
BACKGROUND_MIN_SIZE = 512
CANONICAL_SIZE = (1024, 1024)
ICO_SIZES = [(size, size) for size in (16, 24, 32, 48, 64, 128, 256)]
MSIX_SIZES = {
    "StoreLogo.png": (50, 50),
    "Square44x44Logo.png": (44, 44),
    "Square71x71Logo.png": (71, 71),
    "Square150x150Logo.png": (150, 150),
}
# Android 图标五档标准密度：(Legacy 48dp 像素尺寸, Adaptive 108dp 图层像素尺寸)
ANDROID_MIPMAP_DENSITIES = {
    "mdpi": (48, 108),
    "hdpi": (72, 162),
    "xhdpi": (96, 216),
    "xxhdpi": (144, 324),
    "xxxhdpi": (192, 432),
}
# Adaptive Icon 108dp 画布中：中心 72dp 为系统蒙版视口，0.58 缩放确保前景四角在正圆与超椭圆蒙版下均完整无裁切
ANDROID_ADAPTIVE_VIEWPORT_RATIO = 72 / 108
ANDROID_ADAPTIVE_FOREGROUND_SCALE = 0.58
ANDROID_ADAPTIVE_ICON_XML = (
    '<?xml version="1.0" encoding="utf-8"?>\n'
    '<adaptive-icon xmlns:android="http://schemas.android.com/apk/res/android">\n'
    '    <background android:drawable="@mipmap/ic_launcher_background" />\n'
    '    <foreground android:drawable="@mipmap/ic_launcher_foreground" />\n'
    '</adaptive-icon>\n'
).encode("utf-8")
# Apple 26+ Icon Composer (.icon) 前景缩放比例：在 macOS/iOS 原生超椭圆内保留均衡呼吸边距
APPLE_ICON_FOREGROUND_SCALE = 0.92
# 四端品牌图标统一以标准 sRGB（IEC 61966-2.1）为唯一色彩空间真源
SRGB_PROFILE = ImageCms.createProfile("sRGB")
# PNG sRGB chunk 渲染意图：0 = Perceptual（ISO/IEC 15948）
PNG_SRGB_RENDERING_INTENT = b"\x00"


def normalize_to_srgb_rgba(image: Image.Image) -> Image.Image:
    """将源图像素规范化到标准 sRGB RGBA，并清除旧 ICC 等元数据残留。"""
    icc_profile = image.info.get("icc_profile")
    rgba = image.convert("RGBA")
    if icc_profile:
        try:
            source_profile = ImageCms.ImageCmsProfile(io.BytesIO(icc_profile))
            rgba = ImageCms.profileToProfile(
                rgba,
                source_profile,
                SRGB_PROFILE,
                renderingIntent=ImageCms.Intent.RELATIVE_COLORIMETRIC,
                outputMode="RGBA",
                flags=ImageCms.Flags.BLACKPOINTCOMPENSATION,
            )
        except (OSError, ImageCms.PyCMSError) as error:
            raise ValueError(f"应用图标源图 ICC 色彩配置无效：{error}") from error
    rgba.info.clear()
    return rgba


def read_source(path: Path, min_size: int) -> Image.Image:
    if not path.is_file():
        raise ValueError(f"缺少应用图标源图：{path.relative_to(ROOT).as_posix()}")
    with Image.open(path) as image:
        image.load()
        if image.format != "PNG":
            raise ValueError(f"应用图标源图必须是 PNG：{path}")
        if image.width != image.height or image.width < min_size:
            raise ValueError(f"应用图标源图必须是至少 {min_size}×{min_size} 的正方形：{path}")
        rgba = normalize_to_srgb_rgba(image)
    return rgba


def resized(image: Image.Image, size: tuple[int, int]) -> Image.Image:
    return image.resize(size, Image.Resampling.LANCZOS)


def png_bytes(image: Image.Image) -> bytes:
    """输出带标准 PNG sRGB chunk 的 PNG 字节流，确保四端与开发机预览色彩标签一致。"""
    pnginfo = PngImagePlugin.PngInfo()
    pnginfo.add(b"sRGB", PNG_SRGB_RENDERING_INTENT)
    output = io.BytesIO()
    image.save(output, format="PNG", pnginfo=pnginfo, icc_profile=None)
    return output.getvalue()


def ico_bytes(image: Image.Image) -> bytes:
    output = io.BytesIO()
    image.save(output, format="ICO", sizes=ICO_SIZES)
    return output.getvalue()


def prepare_background_rgb(background: Image.Image) -> Image.Image:
    """将纯背景源图规整为无 Alpha 的 1024×1024 RGB 图像（保留完整 2D 渐变，去除外圈抗锯齿 alpha）。"""
    rgb = background.convert("RGB")
    return resized(rgb, CANONICAL_SIZE) if rgb.size != CANONICAL_SIZE else rgb


def prepare_foreground_rgba(transparent: Image.Image) -> Image.Image:
    """校验透明前景源图并规整到 1024×1024 RGBA。"""
    if transparent.getchannel("A").getextrema()[0] == 255:
        raise ValueError("透明前景源图没有透明像素：Assets/icon-transparent.png")
    return resized(transparent, CANONICAL_SIZE) if transparent.size != CANONICAL_SIZE else transparent


def apple_app_icon_json(background_rgb: Image.Image) -> bytes:
    """生成 macOS/iOS 26+ 共享的 Icon Composer 规范 icon.json。

    背景层使用完整 2D 渐变位图 background.png 保持品牌色零失真；
    前景层关闭 glass 与 specular 浮雕高光，直接保留原图干净的纸面质感与原生微投影。
    """
    width, height = background_rgb.size
    pixels = background_rgb.load()
    mid_x = width // 2
    top = pixels[mid_x, 0]
    bottom = pixels[mid_x, height - 1]
    spec = {
        "fill": {
            "linear-gradient": [
                f"srgb:{top[0] / 255:.5f},{top[1] / 255:.5f},{top[2] / 255:.5f},1.00000",
                f"srgb:{bottom[0] / 255:.5f},{bottom[1] / 255:.5f},{bottom[2] / 255:.5f},1.00000",
            ]
        },
        "groups": [
            {
                "specular": False,
                "layers": [
                    {
                        "glass": False,
                        "image-name": "foreground.png",
                        "name": "Foreground",
                        "position": {
                            "scale": APPLE_ICON_FOREGROUND_SCALE,
                            "translation-in-points": [0, 0],
                        },
                    }
                ],
            },
            {
                "specular": False,
                "layers": [
                    {
                        "glass": False,
                        "image-name": "background.png",
                        "name": "Background",
                    }
                ],
            },
        ],
        "supported-platforms": {
            "squares": "shared",
        },
    }
    return (json.dumps(spec, indent=2) + "\n").encode("utf-8")


def android_adaptive_background(background_rgb: Image.Image, size: int) -> Image.Image:
    """生成 108dp Adaptive 2D 背景层：完整 2D 背景映射到中心 72dp 视口，四周 18dp 出血区做边界像素延展。"""
    viewport = round(size * ANDROID_ADAPTIVE_VIEWPORT_RATIO)
    offset = (size - viewport) // 2
    center = resized(background_rgb, (viewport, viewport))
    canvas = Image.new("RGB", (size, size))
    canvas.paste(center, (offset, offset))

    top_row = center.crop((0, 0, viewport, 1))
    bottom_row = center.crop((0, viewport - 1, viewport, viewport))
    canvas.paste(top_row.resize((viewport, offset), Image.Resampling.NEAREST), (offset, 0))
    bottom_height = size - offset - viewport
    canvas.paste(bottom_row.resize((viewport, bottom_height), Image.Resampling.NEAREST), (offset, offset + viewport))

    left_col = canvas.crop((offset, 0, offset + 1, size))
    right_col = canvas.crop((offset + viewport - 1, 0, offset + viewport, size))
    canvas.paste(left_col.resize((offset, size), Image.Resampling.NEAREST), (0, 0))
    right_width = size - offset - viewport
    canvas.paste(right_col.resize((right_width, size), Image.Resampling.NEAREST), (offset + viewport, 0))
    return canvas


def android_adaptive_foreground(foreground_rgba: Image.Image, size: int) -> Image.Image:
    """生成 108dp Adaptive 前景层：透明前景按安全区比例缩放并居中。"""
    fg_size = round(size * ANDROID_ADAPTIVE_FOREGROUND_SCALE)
    fg = resized(foreground_rgba, (fg_size, fg_size))
    canvas = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    offset = (size - fg_size) // 2
    canvas.paste(fg, (offset, offset), fg)
    return canvas


def build_assets(transparent: Image.Image, background: Image.Image) -> dict[Path, bytes]:
    foreground_rgba = prepare_foreground_rgba(transparent)
    background_rgb = prepare_background_rgb(background)

    assets = {
        WINDOWS_ICO: ico_bytes(foreground_rgba),
        APPLE_APP_ICON_DIR / "icon.json": apple_app_icon_json(background_rgb),
        APPLE_APP_ICON_DIR / "Assets/background.png": png_bytes(background_rgb),
        APPLE_APP_ICON_DIR / "Assets/foreground.png": png_bytes(foreground_rgba),
        ANDROID_RESOURCES / "mipmap-anydpi-v26/ic_launcher.xml": ANDROID_ADAPTIVE_ICON_XML,
    }
    for density, (legacy_size, adaptive_size) in ANDROID_MIPMAP_DENSITIES.items():
        mipmap_dir = ANDROID_RESOURCES / f"mipmap-{density}"
        assets[mipmap_dir / "ic_launcher.png"] = png_bytes(resized(foreground_rgba, (legacy_size, legacy_size)))
        assets[mipmap_dir / "ic_launcher_background.png"] = png_bytes(
            android_adaptive_background(background_rgb, adaptive_size)
        )
        assets[mipmap_dir / "ic_launcher_foreground.png"] = png_bytes(
            android_adaptive_foreground(foreground_rgba, adaptive_size)
        )

    for filename, size in MSIX_SIZES.items():
        assets[MSIX_ASSETS / filename] = png_bytes(resized(foreground_rgba, size))

    wide = Image.new("RGBA", (310, 150), (0, 0, 0, 0))
    wide_icon = resized(foreground_rgba, (150, 150))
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
        assets = build_assets(
            read_source(TRANSPARENT_SOURCE, FOREGROUND_MIN_SIZE),
            read_source(BACKGROUND_SOURCE, BACKGROUND_MIN_SIZE),
        )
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
