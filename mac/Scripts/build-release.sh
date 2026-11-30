#!/bin/zsh
# Builds Barg for testers: mac/build/Barg-<version>.zip
#
#   mac/Scripts/build-release.sh
#       Archives with Xcode's automatic signing for your team, signs with the team's
#       cloud-managed Developer ID certificate, notarizes through the Xcode account and
#       staples the ticket. Needs the team signed in under Xcode → Settings → Accounts.
#       The team ID comes from BARG_TEAM_ID or mac/Config/Signing.local.xcconfig.
#   ADHOC=1 mac/Scripts/build-release.sh
#       Ad-hoc signed, not notarized, for anyone without the team: testers then need
#       System Settings → Privacy & Security → Open Anyway (see README).
set -euo pipefail
cd "${0:A:h}/.."
mkdir -p build
log=build/release.log
: > "$log"

if [[ -n "${ADHOC:-}" ]]; then
    derived=build/DerivedData
    xcodebuild -project Barg.xcodeproj -scheme Barg -configuration Release -derivedDataPath "$derived" \
        ARCHS=arm64 CODE_SIGN_STYLE=Manual CODE_SIGN_IDENTITY=- DEVELOPMENT_TEAM= clean build >> "$log" 2>&1 \
        || { tail -30 "$log"; exit 1; }
    app="$derived/Build/Products/Release/Barg.app"
else
    team=${BARG_TEAM_ID:-$(sed -n 's/^[[:space:]]*DEVELOPMENT_TEAM[[:space:]]*=[[:space:]]*\([A-Z0-9]*\).*/\1/p' Config/Signing.local.xcconfig 2>/dev/null || true)}
    if [[ -z "$team" || "$team" == YOUR_TEAM_ID ]]; then
        echo "No team ID: set BARG_TEAM_ID or create mac/Config/Signing.local.xcconfig (see the README),"
        echo "or run ADHOC=1 $0 for an ad-hoc build."
        exit 1
    fi
    export_options=build/ExportOptions.plist
    # Developer ID, signed with Xcode's cloud-managed certificate and sent to Apple's notary service.
    cat > "$export_options" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>method</key><string>developer-id</string>
	<key>signingStyle</key><string>automatic</string>
	<key>teamID</key><string>$team</string>
	<key>destination</key><string>upload</string>
</dict>
</plist>
PLIST
    archive=build/Barg.xcarchive export=build/export
    rm -rf "$archive" "$export"
    echo "archiving…"
    # ARCHS on the command line reaches the BargCore package too (Apple Silicon only; Float16 is arm64-only).
    xcodebuild -project Barg.xcodeproj -scheme Barg -configuration Release -archivePath "$archive" \
        ARCHS=arm64 CODE_SIGN_STYLE=Automatic CODE_SIGN_IDENTITY="Apple Development" DEVELOPMENT_TEAM="$team" \
        -allowProvisioningUpdates archive >> "$log" 2>&1 || { tail -30 "$log"; exit 1; }
    echo "signing with Developer ID and sending to Apple's notary service…"
    xcodebuild -exportArchive -archivePath "$archive" -exportPath "$export" \
        -exportOptionsPlist "$export_options" -allowProvisioningUpdates >> "$log" 2>&1 \
        || { tail -30 "$log"; exit 1; }
    # Notarization usually takes a few minutes; the notarized, stapled app can be exported once it is done.
    for attempt in {1..60}; do
        if xcodebuild -exportNotarizedApp -archivePath "$archive" -exportPath "$export" >> "$log" 2>&1; then break; fi
        (( attempt == 60 )) && { echo "not notarized after 30 minutes; see $log"; exit 1; }
        echo "waiting for notarization ($attempt)…"
        sleep 30
    done
    app="$export/Barg.app"
    xcrun stapler validate "$app"
    spctl --assess --type execute --verbose=4 "$app"
fi

codesign --verify --deep --strict --verbose=1 "$app"
version=$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$app/Contents/Info.plist")
zip="build/Barg-$version.zip"
rm -f "$zip"
ditto -c -k --keepParent "$app" "$zip"
echo "$zip"
