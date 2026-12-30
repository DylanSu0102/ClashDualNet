#!/bin/sh
set -eu

SRC_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$SRC_DIR"

VERSION="3.1.1"
DIST_DIR="$SRC_DIR/dist"
PUBLISH_DIR="$SRC_DIR/bin/Release/net10.0-windows/win-x64/publish"
EXE_NAME="ClashDualNet.exe"
ZIP_PATH="$DIST_DIR/ClashDualNet-v${VERSION}-Windows-x64.zip"
README_PATH="$DIST_DIR/README-Windows.txt"

echo "=== 1. Ensuring Assets/AppIcon.ico ==="
if [ ! -f "$SRC_DIR/Assets/AppIcon.ico" ]; then
  swiftc -O -swift-version 5 "$SRC_DIR/gen_ico.swift" -o "$SRC_DIR/gen_ico"
  "$SRC_DIR/gen_ico" "$SRC_DIR/../assets/icon_source.jpg" "$SRC_DIR/Assets/AppIcon.ico"
fi

echo "=== 2. Publishing self-contained win-x64 single-file EXE ==="
dotnet publish "$SRC_DIR/ClashDualNet.csproj" \
  -c Release \
  -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true

echo "=== 3. Packaging dist/ ==="
mkdir -p "$DIST_DIR"
rm -f "$DIST_DIR/$EXE_NAME" "$ZIP_PATH"
cp "$PUBLISH_DIR/$EXE_NAME" "$DIST_DIR/$EXE_NAME"

cat <<'EOF' > "$README_PATH"
ClashDualNet (Windows x64 v3.1.1) 使用说明
==========================================

本程序为免安装单文件版（已内置 .NET 运行环境，无需额外安装依赖），
专门针对 Windows 双网卡代理场景设计：
- USB 无线 Wi-Fi 模块（如 UGREEN AX900 / Realtek / TP-Link 等，自动显示 SSID 和信号）
- Android 手机 USB 网络共享（RNDIS，Windows 10/11 原生免驱）
- iPhone USB 网络共享 / USB 有线网卡

【使用步骤】
1. 确保已安装并运行过一次 Clash Verge Rev。
2. 插入 USB 无线网卡（连上手机热点）或插上手机开启「USB 网络共享」。
3. 双击运行「ClashDualNet.exe」：
   - 在上方下拉框选择你的外网副网卡（可看到网卡类型、SSID、IP）
   - 点击「设为副网卡 (Metric=500)」，在 UAC 弹窗允许管理员权限
     * 这样副网卡只供 Clash Verge 代理使用，不会抢占公司内网 / 默认路由
   - 在「网卡与限额」页点一次「写入 TUN 内网排除规则」（只需一次）
   - 点击「外网副网卡模式」，程序会自动更新 Clash Verge 扩展脚本并重启 Clash Verge
4. 若某天不需要 USB 网络，点击「默认网络模式」即可一键切回系统主网卡。

【主要功能】
- 右下角系统托盘小图标：右键快速切换模式、查看今日流量、一键重启 Clash Verge
- 流量统计与控制：按副网卡统计今日 / 本周期用量、7 天趋势、日/月限额、
  大流量偷跑告警、超额 100% 自动关闭 Clash TUN、断线防泄漏自动关 TUN
- 会话耗流排行：查看本次会话 Top 5 代理域名/进程（自动兼容命名管道与本地 HTTP），支持一键断开连接
- 自动识别 Clash Verge 路径（支持 5 层探测 + 手动浏览选择并持久化）
- 主/副网卡网段冲突检测：两边同为 192.168.1.x 等冲突网段时自动预警
- 日志位置：%LOCALAPPDATA%\ClashNetSwitcher\app.log

【常见问题】
- 若 Windows Defender / SmartScreen 提示“未知发布者”：点「更多信息」→「仍要运行」。
- 如需彻底取消副网卡低优先级：在「网卡与限额」页点击「恢复自动跃点数」。
EOF

(cd "$DIST_DIR" && zip -q -r "$ZIP_PATH" "$EXE_NAME" "README-Windows.txt")

echo "=== 4. Verifying PE32+ executable ==="
file "$DIST_DIR/$EXE_NAME"
ls -lh "$DIST_DIR"
