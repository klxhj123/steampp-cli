#!/bin/bash
# 生成 .deb 包（在 Linux 上执行，需要 dpkg-deb）
set -e

VERSION="1.0.0"
ARCH="amd64"
ROOT="$(cd "$(dirname "$0")" && pwd)"
BIN="$ROOT/../publish/linux-x64/steampp"
STAGE="$ROOT/build/steampp_${VERSION}_${ARCH}"
OUT="$ROOT/../dist"

[ -f "$BIN" ] || { echo "找不到二进制: $BIN"; exit 1; }

rm -rf "$ROOT/build"
mkdir -p "$STAGE"

# 目录结构
cp -r "$ROOT/steampp-deb/DEBIAN" "$STAGE/"
cp -r "$ROOT/steampp-deb/lib"    "$STAGE/"
mkdir -p "$STAGE/usr/bin"

cp "$BIN" "$STAGE/usr/bin/steampp"
chmod 755 "$STAGE/usr/bin/steampp"

# 控制脚本权限
chmod 755 "$STAGE/DEBIAN"/postinst "$STAGE/DEBIAN"/postrm "$STAGE/DEBIAN"/control 2>/dev/null || true

# 修正 Installed-Size（KB）
SIZE=$(du -sk "$STAGE/usr" | cut -f1)
sed -i "s/^Installed-Size: .*/Installed-Size: $SIZE/" "$STAGE/DEBIAN/control"
sed -i "s/^Version: .*/Version: $VERSION/" "$STAGE/DEBIAN/control"

mkdir -p "$OUT"
dpkg-deb --build --root-owner-group "$STAGE" "$OUT/steampp_${VERSION}_${ARCH}.deb"

echo "已生成: $OUT/steampp_${VERSION}_${ARCH}.deb"
dpkg-deb -I "$OUT/steampp_${VERSION}_${ARCH}.deb"
