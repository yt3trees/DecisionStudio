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
build="${APP_BUILD:-1}"
version="${APP_VERSION:-0.0.${build}}"
if ! [[ "$build" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]]; then
  echo "Invalid APP_BUILD '$build' (expected digits like 42 or 1.2.3)." >&2
  exit 1
fi
if ! [[ "$version" =~ ^[0-9]+(\.[0-9]+){0,2}$ ]]; then
  echo "Invalid APP_VERSION '$version' (expected digits like 1.2.3 or 0.0.42)." >&2
  exit 1
fi
identity="${MAC_SIGN_IDENTITY:--}"
min_macos=14.0   # .NET 10 supports macOS 14 and later.

# Fail fast if partial notarization credentials are supplied or identity is ad hoc.
if [ -n "${APPLE_ID:-}" ] || [ -n "${APPLE_TEAM_ID:-}" ] || [ -n "${APPLE_APP_PASSWORD:-}" ]; then
  if [ -z "${APPLE_ID:-}" ] || [ -z "${APPLE_TEAM_ID:-}" ] || [ -z "${APPLE_APP_PASSWORD:-}" ]; then
    echo "Notarization requires all three of APPLE_ID, APPLE_TEAM_ID, and APPLE_APP_PASSWORD." >&2
    exit 1
  fi
  if [ "$identity" = "-" ]; then
    echo "Notarization requires MAC_SIGN_IDENTITY to be set (cannot use ad-hoc signing)." >&2
    exit 1
  fi
fi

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
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:GenerateDocumentationFile=false \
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
# Exclude dev-only sample generator scripts (including Windows GDI+ generators) from user seed data.
find "$res/seed/samples" -type f \( -name 'New-*.ps1' -o -name 'New-*.py' \) -delete

iconset="$out/tmp/AppIcon.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
  sips -z $size $size "$root/mac/Resources/AppIcon.png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  sips -z $((size * 2)) $((size * 2)) "$root/mac/Resources/AppIcon.png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$res/AppIcon.icns"

cp "$root/mac/Info.plist" "$app/Contents/Info.plist"
plutil -replace CFBundleShortVersionString -string "$version" "$app/Contents/Info.plist"
plutil -replace CFBundleVersion -string "$build" "$app/Contents/Info.plist"
plutil -replace LSMinimumSystemVersion -string "$min_macos" "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"

echo "==> sign ($identity)"
sign() {
  local target="$1"
  local entitlements="${2:-}"
  local options=(--force --options runtime --sign "$identity")
  if [ -n "$entitlements" ]; then options+=(--entitlements "$entitlements"); fi
  # Apple's time stamp needs a real certificate.
  if [ "$identity" != "-" ]; then options+=(--timestamp); fi
  codesign "${options[@]}" "$target"
}
is_valid_signed_dependency() {
  local target="$1"
  codesign --verify --strict "$target" 2>/dev/null || return 1
  local info
  info="$(codesign -dvv "$target" 2>&1 || true)"
  [[ "$info" == *"Authority=Developer ID Application"* ]] || return 1
  grep -Eq '^CodeDirectory .*flags=.*(\(runtime\)|runtime)' <<< "$info" || return 1
  grep -Eq '^Timestamp=[^[:space:]]+' <<< "$info" || return 1
  ! grep -q '^Timestamp=none$' <<< "$info" || return 1
  return 0
}
while IFS= read -r -d '' file; do
  [[ "$(file -b "$file")" == *Mach-O* ]] || continue
  case "$file" in
    "$res/app/Decision.Web"|"$res/app/Decision.Mcp"|"$res/app/Decision.Cli")
      sign "$file" "$root/mac/DecisionStudio.dotnet.entitlements"
      continue
      ;;
  esac
  # Keep the signature GitHub put on its Copilot runtime only if it passes strict Developer ID + runtime + timestamp checks.
  if is_valid_signed_dependency "$file"; then continue; fi
  # Native libraries (.dylib/.so) are signed with hardened runtime only and no app entitlements.
  sign "$file"
done < <(find "$res/app" -type f -print0)
sign "$app" "$root/mac/DecisionStudio.entitlements"
codesign --verify --strict --deep "$app"

if [ "$identity" != "-" ] && [ -n "${APPLE_ID:-}" ]; then
  echo "==> notarize app"
  app_zip="$out/tmp/DecisionStudio-$rid-app.zip"
  ditto -c -k --keepParent "$app" "$app_zip"
  xcrun notarytool submit "$app_zip" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" --password "$APPLE_APP_PASSWORD" --wait
  xcrun stapler staple "$app"
  rm -f "$app_zip"
fi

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
    echo "==> notarize dmg"
    xcrun notarytool submit "$dmg" --apple-id "$APPLE_ID" --team-id "$APPLE_TEAM_ID" --password "$APPLE_APP_PASSWORD" --wait
    xcrun stapler staple "$dmg"
  fi
fi
rm -rf "${out:?}/tmp"
echo "Done: $dmg"
