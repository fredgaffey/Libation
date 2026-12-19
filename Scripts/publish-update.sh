#!/bin/bash
# Build the Libation phone app and publish it on speechwarp.pebnum.com: each phone then shows "Update ready" and
# installs it with a tap (Android asks to confirm; iOS shows Apple's install prompt). No cable needed.
#
#   Scripts/publish-update.sh "what changed"            both
#   Scripts/publish-update.sh "what changed" ios        iPhone only
#   Scripts/publish-update.sh "what changed" android    Pixel only
#
# Uploads about 75 MB per app: run it on proper Wi-Fi, not a phone's hotspot.
#
#   LIBATION_QUICK=1       iOS build without LLVM (MtouchUseLlvm=false): still fully AOT, no interpreter, about 3x faster to
#                          build (measured 313 s -> 111 s) but slower generated code. Use for dev builds, not release builds.
#   LIBATION_NO_UPLOAD=1   build and check signatures only; contacts nothing and needs no admin key.
set -euo pipefail
cd "$(dirname "$0")/../Source"

NOTES=${1:-}
WHICH=${2:-both}
BASE=${SPEECHWARP_URL:-https://speechwarp.pebnum.com}
KEY=""; [[ -n ${LIBATION_NO_UPLOAD:-} ]] || KEY=$(cat "$HOME/.config/speechwarp/admin-key")
EXTRA=(); [[ -n ${LIBATION_QUICK:-} ]] && EXTRA+=(-p:MtouchUseLlvm=false)
BUILD=$(( ($(date +%s) - 1767225600) / 60 ))
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
export ANDROID_HOME=$HOME/Library/Android/sdk
export JAVA_HOME="/Applications/Android Studio.app/Contents/jbr/Contents/Home"
OUT=$(mktemp -d)
trap 'rm -rf "$OUT"' EXIT

[ -f LibationMobile/remote-log.json ] || { echo "LibationMobile/remote-log.json is missing: the app would never find updates."; exit 1; }

# Uploads run in the background, so the next build starts at once; the script waits for them at the end.
# Each build is named by the hash of its binary (the iOS executable, the Android APK): the app works out the same hash
# of itself and shows it in Settings, so it is plain which build a phone has. The build number stays, for iOS and
# Android to compare.
upload() { # platform file version bundle-id hash
  [[ -n ${LIBATION_NO_UPLOAD:-} ]] && { echo "LIBATION_NO_UPLOAD: not uploading $1 $5"; return; }
  echo "Uploading $1 $5, $(du -h "$2" | cut -f1), while going on"
  ( curl -4 -sf -X PUT "$BASE/admin/releases/$1" -H "Authorization: Bearer $KEY" \
      -H "x-build: $BUILD" -H "x-version: $3" -H "x-bundle-id: $4" -H "x-title: Libation" -H "x-notes: $NOTES" -H "x-hash: $5" \
      -H "content-type: application/octet-stream" --data-binary @"$2" >/dev/null \
    && echo "$1 uploaded: $5 (build $BUILD) is live" || echo "$1 upload FAILED" ) &
}

if [[ $WHICH == both || $WHICH == ios ]]; then
  echo "== Building for iPhone, build $BUILD (about 10 minutes; LIBATION_QUICK=1 about 2)"
  # The extensions get this build's number too, which iOS checks against the app's (about 10 seconds).
  LIBATION_TEAM=8MRYU2W3TU LIBATION_BUILD=$BUILD LIBATION_DEVICE_ONLY=1 LibationMobile.iOS/Widget/build-widget.sh 2>&1 | grep -E "error:" | grep -v "exit code 0" || true
  dotnet build LibationMobile.iOS/LibationMobile.iOS.csproj -c Release -r ios-arm64 -p:ValidateXcodeVersion=false -p:ApplicationVersion=$BUILD --no-restore ${EXTRA[@]+"${EXTRA[@]}"} 2>&1 \
    | grep -E " error |Build succeeded" | sort -u
  APP=LibationMobile.iOS/bin/Release/net10.0-ios/ios-arm64/LibationMobile.iOS.app
  # iOS refuses the whole app if any part's signature is broken, and says nothing: check every part first.
  bad=0
  for part in "$APP" "$APP"/PlugIns/*.appex "$APP"/Extensions/*.appex "$APP"/Frameworks/*.framework; do
    [ -e "$part" ] || continue
    codesign --verify --strict "$part" 2>/dev/null || { echo "BROKEN SIGNATURE: ${part#$APP/}"; bad=1; }
  done
  [[ $bad == 0 ]] || { echo "Not uploading: iOS would refuse this build."; exit 1; }
  mkdir -p "$OUT/Payload" && cp -R "$APP" "$OUT/Payload/"
  (cd "$OUT" && zip -qry libation.ipa Payload)
  upload ios "$OUT/libation.ipa" "$(plutil -extract CFBundleShortVersionString raw "$APP/Info.plist")" "$(plutil -extract CFBundleIdentifier raw "$APP/Info.plist")" \
    "$(shasum -a 256 "$APP/LibationMobile.iOS" | cut -c1-12)"
fi

if [[ $WHICH == both || $WHICH == android ]]; then
  echo "== Building for Android, build $BUILD (about 3 minutes)"
  dotnet build LibationMobile.Android/LibationMobile.Android.csproj -c Release -p:AndroidPackageFormat=apk -p:ApplicationVersion=$BUILD --no-restore \
    -p:AndroidSdkDirectory="$ANDROID_HOME" "-p:JavaSdkDirectory=$JAVA_HOME" 2>&1 | grep -E " error |Build succeeded" | sort -u
  cp LibationMobile.Android/bin/Release/net10.0-android/io.github.freddygaffey.libationmobile-Signed.apk "$OUT/libation.apk"
  upload android "$OUT/libation.apk" 0.1 io.github.freddygaffey.libationmobile "$(shasum -a 256 "$OUT/libation.apk" | cut -c1-12)"
fi

wait
[[ -z ${LIBATION_NO_UPLOAD:-} ]] || { echo "Built build $BUILD, nothing uploaded."; exit 0; }
echo "Published build $BUILD. Phones offer it the next time the app opens, or within 5 minutes while it is open."
echo "To have them look now:  Server/speechwarp/sw cmd '*' update"
