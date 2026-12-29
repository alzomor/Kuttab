#!/usr/bin/env bash
# Builds the test app with plain SDK tools (no Gradle).
set -euo pipefail
cd "$(dirname "$0")"
SDK="${ANDROID_HOME:-$HOME/Android/Sdk}"; BT="$SDK/build-tools/36.1.0"; JAR="$SDK/platforms/android-36/android.jar"
OUT=../build/android; rm -rf "$OUT"; mkdir -p "$OUT/classes"
javac -nowarn -source 11 -target 11 -classpath "$JAR" -d "$OUT/classes" $(find src -name '*.java') 2>&1 | grep -v "^warning\|^[0-9] warning\|^Note" || true
"$BT/d8" --lib "$JAR" --min-api 33 --output "$OUT" $(find "$OUT/classes" -name '*.class')
"$BT/aapt2" link -I "$JAR" --manifest AndroidManifest.xml -o "$OUT/u.apk"
(cd "$OUT" && jar uf u.apk classes.dex)
"$BT/zipalign" -f 4 "$OUT/u.apk" "$OUT/a.apk"
"$BT/apksigner" sign --ks "$HOME/.android/debug.keystore" --ks-pass pass:android --out "$OUT/asrtest.apk" "$OUT/a.apk"
ls -l "$OUT/asrtest.apk"
