#!/bin/bash
# 生成本地 apt 仓库索引并签名（在 Linux 上执行）
# 用法: ./make-repo.sh <deb目录> <仓库输出目录> <GPG_KEY_ID>
set -e

DEB_DIR="${1:-../dist}"
REPO_DIR="${2:-../repo}"
KEY_ID="$3"

mkdir -p "$REPO_DIR/pool/main"
cp "$DEB_DIR"/*.deb "$REPO_DIR/pool/main/" 2>/dev/null || true

cd "$REPO_DIR"

# 生成 Packages / Packages.gz
dpkg-scanpackages pool/main /dev/null > Packages
gzip -kf Packages

# 生成 Release
cat > Release <<EOF
Origin: SteamPP
Label: SteamPP
Suite: stable
Codename: stable
Architectures: amd64
Components: main
Description: SteamPP CLI apt repository
Date: $(date -Ru)
EOF

apt-ftparchive release . >> Release

if [ -n "$KEY_ID" ]; then
    gpg --default-key "$KEY_ID" -abs -o Release.gpg Release
    gpg --default-key "$KEY_ID" --clearsign -o InRelease Release
    echo "已签名。客户端导入公钥:"
    echo "  curl -fsSL https://你的域名/steampp.gpg | sudo gpg --dearmor -o /usr/share/keyrings/steampp.gpg"
fi

echo "仓库已生成: $(pwd)"
