#!/usr/bin/env bash
set -euo pipefail

# Native Mac build: Apple Silicon only. Does not delete any previous output.
project_root="$(cd "$(dirname "$0")/.." && pwd)"
cd "$project_root"
if [[ "$(uname -s)" != Darwin || "$(uname -m)" != arm64 ]]; then
  echo 'Run this script on an Apple Silicon Mac.' >&2
  exit 1
fi
command -v dotnet >/dev/null || { echo '.NET 8 SDK is required for building.' >&2; exit 1; }
mkdir -p "$project_root/artifacts"
stage="$(mktemp -d "$project_root/artifacts/macos-build.XXXXXX")"
bundle="$stage/Mint.app"
mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources" "$project_root/dist/macOS"
dotnet publish src/MintOtp.Desktop/MintOtp.Desktop.csproj -c Release -r osx-arm64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false -p:EnableCompressionInSingleFile=true \
  -p:EnableSingleFileAnalyzer=false -p:DebugType=None -p:DebugSymbols=false -o "$bundle/Contents/MacOS"
cp packaging/macos/Info.plist "$bundle/Contents/Info.plist"
cp src/MintOtp.Desktop/Assets/Mint.icns "$bundle/Contents/Resources/Mint.icns"
cp packaging/macos/ThirdPartyNotices.txt "$bundle/Contents/Resources/ThirdPartyNotices.txt"
find "$bundle/Contents/MacOS" -type f ! -name '*.json' -exec chmod 755 {} \;
# Ad-hoc by default. To use a real certificate, pass its public keychain identity
# through MINT_SIGNING_IDENTITY; no signing credentials are embedded in this repo.
identity="${MINT_SIGNING_IDENTITY:--}"
codesign --force --deep --sign "$identity" --entitlements packaging/macos/Entitlements.plist "$bundle"
codesign --verify --deep --strict --verbose=2 "$bundle"
"$bundle/Contents/MacOS/Mint" --self-test
ln -s /Applications "$stage/Applications"
version="$(/usr/libexec/PlistBuddy -c 'Print CFBundleShortVersionString' packaging/macos/Info.plist)"
output="$project_root/dist/macOS/Mint-$version-AppleSilicon.dmg"
if [[ -e "$output" ]]; then
  output="$project_root/dist/macOS/Mint-$version-AppleSilicon-$(date +%Y%m%d-%H%M%S).dmg"
fi
hdiutil create -volname 'Mint Apple Silicon' -srcfolder "$stage" -format UDZO "$output"
hdiutil verify "$output"
echo "DMG: $output"
