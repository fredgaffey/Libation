#!/bin/bash
# Build the Libation phone app and install it on whichever phones are connected: the iPhone by cable (or on the same
# Wi-Fi as this Mac), the Pixel by USB. Downloads, sign-in and listening history on the phones are kept.
#
#   Scripts/push-to-phone.sh            build both, install on what is connected
#   Scripts/push-to-phone.sh ios        iPhone only
#   Scripts/push-to-phone.sh android    Pixel only
#   NO_BUILD=1 Scripts/push-to-phone.sh install the last build without building again
#
# Builds use only what is already on this Mac: no downloads, so it is fine on a hotspot.
set -uo pipefail
cd "$(dirname "$0")/../Source"

IPHONE=00008110-001005003450401E
WHICH=${1:-both}
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
export ANDROID_HOME=$HOME/Library/Android/sdk
export JAVA_HOME="/Applications/Android Studio.app/Contents/jbr/Contents/Home"
IOS_APP=LibationMobile.iOS/bin/Release/net10.0-ios/ios-arm64/LibationMobile.iOS.app
APK=LibationMobile.Android/bin/Release/net10.0-android/io.github.freddygaffey.libationmobile-Signed.apk

[ -f LibationMobile/remote-log.json ] || echo "Note: LibationMobile/remote-log.json is missing, so this build will not send logs."

# Goes up with every build, so a build published later (Scripts/publish-update.sh) is always offered as newer.
BUILD=$(( ($(date +%s) - 1767225600) / 60 ))
say() { printf '\n== %s\n' "$*"; }
ok=0

if [[ $WHICH == both || $WHICH == ios ]]; then
  if [[ -z ${NO_BUILD:-} ]]; then
    say "Building for iPhone (about 10 minutes)"
    # The extensions get this build's number too, which iOS checks against the app's (about 10 seconds).
    LIBATION_TEAM=8MRYU2W3TU LIBATION_BUILD=$BUILD LIBATION_DEVICE_ONLY=1 LibationMobile.iOS/Widget/build-widget.sh 2>&1 | grep -E "error:" | grep -v "exit code 0" || true
    dotnet build LibationMobile.iOS/LibationMobile.iOS.csproj -c Release -r ios-arm64 -p:ValidateXcodeVersion=false -p:ApplicationVersion=$BUILD --no-restore 2>&1 \
      | grep -E " error |Build succeeded" | sort -u
  fi
  say "Looking for the iPhone"
  if xcrun devicectl list devices 2>/dev/null | grep $IPHONE | grep -q "available (paired)"; then
    result=$(xcrun devicectl device install app --device $IPHONE "$IOS_APP" 2>&1)
    if grep -q "App installed" <<<"$result"; then
      echo "Installed on the iPhone."; ok=1
    else
      echo "The iPhone did not take it (unlock it and run this again):"
      grep -m1 "ERROR" <<<"$result"
    fi
  else
    echo "iPhone not found. Plug it in with a cable and unlock it (a hotspot from the phone itself does not work)."
  fi
fi

if [[ $WHICH == both || $WHICH == android ]]; then
  if [[ -z ${NO_BUILD:-} ]]; then
    say "Building for Android (about 3 minutes)"
    dotnet build LibationMobile.Android/LibationMobile.Android.csproj -c Release -p:AndroidPackageFormat=apk -p:ApplicationVersion=$BUILD --no-restore \
      -p:AndroidSdkDirectory="$ANDROID_HOME" "-p:JavaSdkDirectory=$JAVA_HOME" 2>&1 | grep -E " error |Build succeeded" | sort -u
  fi
  say "Looking for the Pixel"
  if adb devices | grep -qw device; then
    if adb install -r "$APK" 2>&1 | grep -q Success; then
      echo "Installed on the Pixel."; ok=1
    else
      echo "The Pixel did not take it: unlock it, allow USB debugging if asked, and run this again."
    fi
  else
    echo "Pixel not found. Plug it in by USB (its hotspot can stay on) and allow USB debugging."
  fi
fi

[[ $ok == 1 ]] && echo && echo "Done. Open the app once so it starts sending its logs."
