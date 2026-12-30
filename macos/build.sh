#!/bin/sh
set -eu

SRC_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SRC_DIR"

VERSION="3.1.2"
BUILD_NUM="6"
APP_NAME="ClashDualNet.app"
BUILD_APP="$SRC_DIR/$APP_NAME"
DIST_DIR="$SRC_DIR/dist"
ZIP_PATH="$DIST_DIR/ClashDualNet-v${VERSION}-macOS-Universal.zip"
README_PATH="$DIST_DIR/README-macOS.txt"

INSTALL_FLAG=0
if [ "${1:-}" = "--install" ]; then
  INSTALL_FLAG=1
fi

INSTALL_DIR="/Applications"
TARGET_APP="$INSTALL_DIR/$APP_NAME"

if [ ! -f "$SRC_DIR/Payload/ReRNDISDaemon" ] || [ ! -f "$SRC_DIR/Payload/rerndisctl" ]; then
  echo "ERROR: Missing macos/Payload/ReRNDISDaemon or rerndisctl." >&2
  echo "See macos/Payload/README.md for how to obtain these GPL-2.0 binaries from JellyBrick/ReRNDIS." >&2
  exit 1
fi

echo "=== 1. Generating AppIcon.icns ==="
swiftc -O -swift-version 5 -target arm64-apple-macosx13.0 gen_icon.swift -o "$SRC_DIR/gen_icon"
"$SRC_DIR/gen_icon" "$SRC_DIR/AppIcon.iconset" "$SRC_DIR/../assets/icon_source.jpg"
iconutil -c icns "$SRC_DIR/AppIcon.iconset" -o "$SRC_DIR/AppIcon.icns"

echo "=== 2. Compiling ClashDualNet v${VERSION} ==="
FRAMEWORKS="-framework SwiftUI -framework AppKit -framework Foundation"

swiftc -O -swift-version 5 -target arm64-apple-macosx13.0 $FRAMEWORKS Models.swift TrafficTracker.swift NetworkManager.swift UpdateChecker.swift main.swift -o "$SRC_DIR/ClashDualNet-arm64"

if swiftc -O -swift-version 5 -target x86_64-apple-macosx13.0 $FRAMEWORKS Models.swift TrafficTracker.swift NetworkManager.swift UpdateChecker.swift main.swift -o "$SRC_DIR/ClashDualNet-x86_64" 2>/dev/null; then
  lipo -create -output "$SRC_DIR/ClashDualNet" "$SRC_DIR/ClashDualNet-arm64" "$SRC_DIR/ClashDualNet-x86_64"
  echo "Built universal binary (arm64 + x86_64)"
else
  cp "$SRC_DIR/ClashDualNet-arm64" "$SRC_DIR/ClashDualNet"
  echo "Built arm64 binary"
fi

echo "=== 3. Assembling app bundle with bundled ReRNDIS Payload ==="
rm -rf "$BUILD_APP"
mkdir -p "$BUILD_APP/Contents/MacOS" "$BUILD_APP/Contents/Resources/Payload"

cp "$SRC_DIR/ClashDualNet" "$BUILD_APP/Contents/MacOS/ClashDualNet"
chmod +x "$BUILD_APP/Contents/MacOS/ClashDualNet"
cp "$SRC_DIR/AppIcon.icns" "$BUILD_APP/Contents/Resources/AppIcon.icns"

cp -p "$SRC_DIR/Payload/ReRNDISDaemon" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/rerndisctl" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/be.zvz.rerndis.daemon.plist" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/feth0-scoped-route.sh" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/com.clashdualnet.feth0-scoped-route.plist" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/usb-fail-safe.sh" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/install-drivers.sh" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/uninstall-drivers.sh" "$BUILD_APP/Contents/Resources/Payload/"
cp -p "$SRC_DIR/Payload/LICENSE-ReRNDIS-GPLv2.txt" "$BUILD_APP/Contents/Resources/Payload/"

cat <<PLIST > "$BUILD_APP/Contents/Info.plist"
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleDisplayName</key>
  <string>ClashDualNet</string>
  <key>CFBundleName</key>
  <string>ClashDualNet</string>
  <key>CFBundleIdentifier</key>
  <string>com.clashdualnet.app</string>
  <key>CFBundleExecutable</key>
  <string>ClashDualNet</string>
  <key>CFBundleIconFile</key>
  <string>AppIcon</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>${VERSION}</string>
  <key>CFBundleVersion</key>
  <string>${BUILD_NUM}</string>
  <key>LSMinimumSystemVersion</key>
  <string>13.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
</dict>
</plist>
PLIST

echo "=== 4. Signing app bundle ==="
codesign --force --deep --sign - "$BUILD_APP"
codesign --verify --deep --strict "$BUILD_APP"

if [ "$INSTALL_FLAG" -eq 1 ]; then
  if [ ! -w "$INSTALL_DIR" ]; then
    INSTALL_DIR="$HOME/Applications"
    mkdir -p "$INSTALL_DIR"
    TARGET_APP="$INSTALL_DIR/$APP_NAME"
  fi
  echo "=== Installing to $TARGET_APP ==="
  rm -rf "$TARGET_APP"
  cp -R "$BUILD_APP" "$TARGET_APP"
  codesign --force --deep --sign - "$TARGET_APP"
  codesign --verify --deep --strict "$TARGET_APP"
fi

echo "=== 5. Creating release package ==="
mkdir -p "$DIST_DIR"
rm -f "$ZIP_PATH"
ditto -c -k --sequesterRsrc --keepParent "$BUILD_APP" "$ZIP_PATH"

cat <<'EOF' > "$README_PATH"
ClashDualNet (macOS Universal v3.1.2) 使用说明
==============================================

本应用已内置 Android USB 网络共享驱动（ReRNDIS 后台守护程序，GPL-2.0）、
feth0 自愈路由守护进程、USB 流量统计与断线防泄漏保护，无需额外安装 ReRNDIS！

【首次使用只需 4 步】
1. 解压后，将「ClashDualNet.app」拖到「应用程序」（/Applications）文件夹。
2. 首次打开若 macOS 提示“无法验证开发者/已损坏”，请任选一种方式放行：
   - 方法 A：在「应用程序」里右键点击该应用 →「打开」→ 再点「打开」；
   - 方法 B：在终端执行一次：xattr -cr /Applications/ClashDualNet.app
3. 打开应用后，点击顶部的「一键安装初始化」，在系统弹窗输入 Mac 登录密码完成安装（只需一次）。
4. 用数据线连接安卓手机并开启「USB 网络共享」，然后打开 Clash Verge Rev 即可。

【平时使用】
- 关闭主窗口后，软件会自动驻留在顶部菜单栏，可随时点击小图标切换：
  * USB 手机网络模式：所有 Clash 代理强制走手机 USB 网络，不泄漏到单位 Wi-Fi
  * Wi-Fi / 默认网络模式：解除 USB 绑定，直接走当前 Wi-Fi
- 在「流量与排行」页可查看今日/本周期 USB 流量、7 天趋势和实时耗流 Top 5 域名/进程。
- 在「限额与驱动」页可设置日/月限额、超额自动断保护、开机静默自启，也可一键修复或卸载驱动。

【前置要求】
- macOS 13.0 及以上（Apple Silicon 与 Intel 通用）
- 已安装 Clash Verge Rev（并启用服务模式 / TUN）

【开源许可说明】
内置的 ReRNDISDaemon 与 rerndisctl 来自 JellyBrick/ReRNDIS（GPL-2.0），
许可说明见应用包内 Contents/Resources/Payload/LICENSE-ReRNDIS-GPLv2.txt。
EOF

echo "SUCCESS: Release zip at $ZIP_PATH"
echo "SUCCESS: Guide at $README_PATH"
