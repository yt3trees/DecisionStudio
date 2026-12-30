#!/usr/bin/env bash
# Builds "Decision Studio.app" and a DMG into dist/. Run on a Mac with the .NET 10 SDK and the Xcode command line tools.
#
#   scripts/publish-mac.sh [arm64|x64]      default: this Mac's own type
#
# Environment (all optional):
#   APP_VERSION, APP_BUILD       version shown in About, and the build number
#   MAC_SIGN_IDENTITY            "Developer ID Application: ..."; without it the app is only signed ad hoc
#   APPLE_ID, APPLE_TEAM_ID, APPLE_APP_PASSWORD   notarize the DMG (needs MAC_SIGN_IDENTITY)
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
case "${1:-$(uname -m)}" in
  arm64) arch=arm64; swift_arch=arm64 ;;
  x64|x86_64) arch=x64; swift_arch=x86_64 ;;
  *) echo "usage: $0 [arm64|x64]" >&2; exit 2 ;;
esac
rid="osx-$arch"
version="${APP_VERSION:-0.0.0}"
build="${APP_BUILD:-1}"
identity="${MAC_SIGN_IDENTITY:--}"
min_macos=14.0   # .NET 10 supports macOS 14 and later.

out="$root/dist/mac-$arch"
app="$out/Decision Studio.app"
res="$app/Contents/Resources"
dmg="$root/dist/DecisionStudio-$rid.dmg"
rm -rf "${out:?}" "${dmg:?}"
mkdir -p "$app/Contents/MacOS" "$res/app" "$res/seed" "$out/tmp"

# One file per program, so that each brings its own runtime and the native libraries can be signed in place.
# _CopilotRid: Decision.Core is built without a RID, and would otherwise bring the Copilot runtime of the build machine.
for project in Decision.Web Decision.Mcp Decision.Cli; do
  echo "==> publish $project ($rid)"
  dotnet publish "$root/src/$project/$project.csproj" -c Release -r "$rid" --self-contained true -m:1 -v minimal \
    -p:PublishSingleFile=true -p:DebugType=None -p:GenerateDocumentationFile=false \
    -p:PublishReferencesDocumentationFiles=false "-p:_CopilotRid=$rid" -o "$res/app"
done
for need in Decision.Web Decision.Mcp Decision.Cli wwwroot/index.html "runtimes/$rid/native"; do
  [ -e "$res/app/$need" ] || { echo "missing from the publish output: $need" >&2; exit 1; }
done

echo "==> shell"
swiftc -swift-version 5 -O -target "$swift_arch-apple-macos$min_macos" -module-name DecisionStudio \
  "$root"/mac/Sources/*.swift -o "$app/Contents/MacOS/DecisionStudio"

echo "==> resources"
cp -R "$root/docs" "$res/app/docs"
cp "$root/LICENSE" "$res/LICENSE.txt"
cp "$root/THIRD-PARTY-NOTICES.txt" "$res/"
cp -R "$root/mac/Resources/en.lproj" "$root/mac/Resources/ja.lproj" "$res/"
# Committed files only: results of running the samples here are not shipped.
git -C "$root" archive HEAD samples pipelines profiles | tar -x -C "$res/seed"

iconset="$out/tmp/AppIcon.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z $size $size "$root/mac/Resources/AppIcon.png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z $((size * 2)) $((size * 2)) "$root/mac/Resources/AppIcon.png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$res/AppIcon.icns"

sed -e "s/@VERSION@/$version/" -e "s/@BUILD@/$build/" -e "s/@MIN_MACOS@/$min_macos/" \
  "$root/mac/Info.plist" > "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"

echo "==> sign ($identity)"
sign() {
  local options=(--force --options runtime --entitlements "$root/mac/DecisionStudio.entitlements" --sign "$identity")
  # Apple's time stamp needs a real certificate.
  if [ "$identity" != "-" ]; then options+=(--timestamp); fi
  codesign "${options[@]}" "$1"
}
while IFS= read -r -d '' file; do
  [[ "$(file -b "$file")" == *Mach-O* ]] || continue
  # Keep the signature GitHub put on its Copilot runtime.
  if [[ "$(codesign -dvv "$file" 2>&1 || true)" == *"Authority=Developer ID Application"* ]]; then continue; fi
  sign "$file"
done < <(find "$res/app" -type f -print0)
sign "$app"
codesign --verify --strict --deep "$app"

echo "==> dmg"
mkdir "$out/tmp/dmg"
cp -R "$app" "$out/tmp/dmg/"
ln -s /Applications "$out/tmp/dmg/Applications"
# hdiutil now and then fails with "Resource busy" while the disk image service catches up.
for attempt in 1 2 3; do
  if hdiutil create -volname "Decision Studio" -srcfolder "$out/tmp/dmg" -format UDZO -ov "$dmg"; then break; fi
  [ "$attempt" -lt 3 ] || exit 1
  sleep 5
done

if [ "$identity" != "-" ]; then
  codesign --force --timestamp --sign "$identity" "$dmg"
  if [ -n "${APPLE_ID:-}" ]; then
    echo "==> notarize"
    xcrun notarytool submit "$dmg" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" --password "$APPLE_APP_PASSWORD" --wait
    xcrun stapler staple "$dmg"
  fi
fi
rm -rf "${out:?}/tmp"
echo "Done: $dmg"
