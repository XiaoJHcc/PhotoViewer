#!/usr/bin/env bash
# 形态验收截图驱动：轮询 app 容器里的截图阶段文件，每遇到新阶段名就截一张图。
# 用法：bash PhotoViewer.iOS/form-check-shots.sh <udid> <bundleId> <输出目录>
# 只截图，不构建、不安装；阶段名 done 即退出（默认 900 秒超时）。
set -uo pipefail

if [ $# -lt 3 ]; then
    echo "usage: $0 <udid> <bundleId> <output-directory> [display]" >&2
    exit 2
fi

UDID="$1"
BUNDLE="$2"
OUT="$3"
DISPLAY_ID="${4:-}"
TIMEOUT="${FORM_SHOTS_TIMEOUT:-900}"

mkdir -p "$OUT"
CONTAINER="$(xcrun simctl get_app_container "$UDID" "$BUNDLE" data 2>/dev/null)" || {
    echo "找不到 $BUNDLE 在 $UDID 上的数据容器" >&2
    exit 3
}
STAGE="$CONTAINER/Documents/Pikro/native-ui-snapshot-stage.txt"
rm -f "$STAGE"

capture_shot() {
    local target="$1"
    if [ -n "$DISPLAY_ID" ]; then
        xcrun simctl io "$UDID" screenshot --display="$DISPLAY_ID" "$target" >/dev/null 2>&1
    elif xcrun simctl io "$UDID" screenshot "$target" >/dev/null 2>&1; then
        return 0
    else
        # 双屏折叠模拟器：同时抓两屏，取当前亮屏（体积较大的一帧）。
        local d1="${target}.d1.png" d3="${target}.d3.png"
        xcrun simctl io "$UDID" screenshot --display=1 "$d1" >/dev/null 2>&1 || true
        xcrun simctl io "$UDID" screenshot --display=3 "$d3" >/dev/null 2>&1 || true
        local s1=0 s3=0
        [ -f "$d1" ] && s1=$(wc -c < "$d1")
        [ -f "$d3" ] && s3=$(wc -c < "$d3")
        if [ "$s3" -gt "$s1" ] && [ -f "$d3" ]; then
            mv -f "$d3" "$target" && rm -f "$d1"
        elif [ -f "$d1" ]; then
            mv -f "$d1" "$target" && rm -f "$d3"
        else
            rm -f "$d1" "$d3"
            return 1
        fi
    fi
}

DEADLINE=$(( $(date +%s) + TIMEOUT ))
LAST=""
while [ "$(date +%s)" -lt "$DEADLINE" ]; do
    if [ -f "$STAGE" ]; then
        NAME="$(cat "$STAGE" 2>/dev/null)"
        if [ -n "$NAME" ] && [ "$NAME" != "$LAST" ]; then
            LAST="$NAME"
            if [ "$NAME" = "done" ]; then
                echo "[form-shots] done"
                exit 0
            fi
            capture_shot "$OUT/$NAME.png" \
                && echo "[form-shots] $NAME" \
                || echo "[form-shots] $NAME 截图失败" >&2
        fi
    fi
    sleep 0.2
done

echo "[form-shots] 超时（${TIMEOUT}s），最后阶段 ${LAST:-无}" >&2
exit 4
