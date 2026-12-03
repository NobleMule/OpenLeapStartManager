#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
APP_PROJ="$REPO_ROOT/src/OpenLeapStartManager.App/OpenLeapStartManager.App.csproj"
OUT_ROOT="$REPO_ROOT/artifacts/publish"

RUNTIMES=("${@:-osx-arm64}")
if [ "$#" -eq 0 ]; then
  RUNTIMES=("win-x64" "osx-arm64" "osx-x64" "linux-x64")
fi

for RID in "${RUNTIMES[@]}"; do
  OUT_DIR="$OUT_ROOT/$RID"
  echo "Publishing OpenLeapStartManager.App for $RID..."
  dotnet publish "$APP_PROJ" \
    -c Release \
    -r "$RID" \
    --self-contained true \
    -p:PublishSingleFile=false \
    -o "$OUT_DIR"

  if [[ "$RID" == linux-* ]]; then
    cp "$SCRIPT_DIR/linux/99-leapstart.rules" "$OUT_DIR/"
    cp "$SCRIPT_DIR/linux/openleapstartmanager.png" "$OUT_DIR/"
  fi

  if [[ "$RID" == osx-* ]]; then
    APP_BUNDLE="$OUT_ROOT/OpenLeapStartManager-${RID}.app"
    rm -rf "$APP_BUNDLE"
    mkdir -p "$APP_BUNDLE/Contents/MacOS" "$APP_BUNDLE/Contents/Resources"
    cp "$SCRIPT_DIR/macos/Info.plist" "$APP_BUNDLE/Contents/Info.plist"
    cp "$SCRIPT_DIR/macos/app-icon.icns" "$APP_BUNDLE/Contents/Resources/app-icon.icns"
    cp -R "$OUT_DIR/"* "$APP_BUNDLE/Contents/MacOS/"
    chmod +x "$APP_BUNDLE/Contents/MacOS/OpenLeapStartManager.App"
    echo "Created macOS bundle: $APP_BUNDLE"
  fi
done

echo "Publish complete: $OUT_ROOT"
