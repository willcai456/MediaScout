#!/usr/bin/env bash
# 构建独立版 Mac App：out/Media Scout.app
#   · 网页服务（src/FireFly.Standalone）自包含发布，不需要另装 .NET；
#   · 菜单栏外壳（src/FireFly.MacApp）用系统自带的 swiftc 编译；
#   · 网盘搜索 PanSou（third_party/pansou，Go）编译进 server 目录，由网页服务启动；
#   · 本机临时签名（ad-hoc），在自己的 Mac 上直接运行。
# 需要 .NET 10 SDK、Go（brew install go）和 Xcode 命令行工具。架构默认跟随本机，可用 RID=osx-x64 / RID=osx-arm64 指定。
set -euo pipefail
cd "$(dirname "$0")/.."

case "${RID:-}" in
  "") case "$(uname -m)" in arm64) RID=osx-arm64 ;; *) RID=osx-x64 ;; esac ;;
esac
case "$RID" in
  osx-arm64) SWIFT_TARGET=arm64-apple-macos13.0; GOARCH=arm64 ;;
  osx-x64) SWIFT_TARGET=x86_64-apple-macos13.0; GOARCH=amd64 ;;
  *) echo "不支持的 RID：$RID" >&2; exit 1 ;;
esac

VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
APP="out/Media Scout.app"
SERVER="$APP/Contents/Resources/server"

rm -rf "$APP" out/AppIcon.iconset
mkdir -p "$APP/Contents/MacOS" "$SERVER"

echo "→ 发布网页服务（$RID）"
dotnet publish src/FireFly.Standalone -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=false -p:DebugType=none -p:GenerateDocumentationFile=false \
  -o "$SERVER" --nologo -v q

echo "→ 编译网盘搜索 PanSou"
# PanSou 依赖的 sonic 在 Go 1.27 上编译不过，固定用 Go 1.25（第一次会自动下载这个版本）
(cd third_party/pansou && GOTOOLCHAIN=go1.25.5 CGO_ENABLED=0 GOOS=darwin GOARCH="$GOARCH" \
  go build -trimpath -ldflags "-s -w" -o "../../$SERVER/pansou" .)
cp third_party/pansou/LICENSE "$SERVER/pansou-LICENSE.txt"

echo "→ 编译菜单栏外壳"
swiftc -O -target "$SWIFT_TARGET" -o "$APP/Contents/MacOS/MediaScout" src/FireFly.MacApp/main.swift

echo "→ 生成图标"
swift src/FireFly.MacApp/make-icon.swift out/AppIcon.iconset
iconutil -c icns -o "$APP/Contents/Resources/AppIcon.icns" out/AppIcon.iconset
rm -rf out/AppIcon.iconset

sed "s/__VERSION__/$VERSION/g" src/FireFly.MacApp/Info.plist > "$APP/Contents/Info.plist"

echo "→ 签名（ad-hoc）"
# 先签里面的每个可执行文件和动态库，再签整个 App
find "$SERVER" -type f \( -perm -u+x -o -name '*.dylib' \) -print0 | while IFS= read -r -d '' f; do
  if file -b "$f" | grep -q 'Mach-O'; then codesign --force --sign - --timestamp=none "$f"; fi
done
codesign --force --sign - --timestamp=none "$APP"
codesign --verify --strict "$APP"

echo "已生成 $APP（$(du -sh "$APP" | cut -f1)）"
