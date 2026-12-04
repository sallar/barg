#!/bin/zsh
# Builds Barg for testers: mac/build/Barg-<version>-mac.zip
#
#   mac/Scripts/build-release.sh
#       Archives with Xcode's automatic signing for your team, signs with the team's
#       cloud-managed Developer ID certificate, notarizes through the Xcode account and
#       staples the ticket. Needs the team signed in under Xcode → Settings → Accounts.
#       The team ID comes from BARG_TEAM_ID or mac/Config/Signing.local.xcconfig.
#   PUBLISH=1 mac/Scripts/build-release.sh
#       The same, then publishes the zip as GitHub release v<version> (tagging the current
#       commit) with gh. Refuses unless the tree is clean, the commit is pushed and the tag
#       is new: bump MARKETING_VERSION in Xcode for each release.
#   ADHOC=1 mac/Scripts/build-release.sh
#       Ad-hoc signed, not notarized, for anyone without the team: testers then need
#       System Settings → Privacy & Security → Open Anyway (see README).
set -euo pipefail
cd "${0:A:h}/.."
mkdir -p build

if [[ -n "${PUBLISH:-}" ]]; then  # checked before the long build, not after it
    [[ -z "${ADHOC:-}" ]] || { echo "PUBLISH needs a notarized build: drop ADHOC=1"; exit 1; }
    command -v gh >/dev/null || { echo "PUBLISH needs the GitHub CLI: brew install gh && gh auth login"; exit 1; }
    [[ -z "$(git status --porcelain)" ]] || { echo "commit your changes first: a release must match a commit"; exit 1; }
    git fetch -q origin
    git merge-base --is-ancestor HEAD "@{upstream}" 2>/dev/null \
        || { echo "push this commit first: the release tag must point to a pushed commit"; exit 1; }
    planned=$(sed -n 's/.*MARKETING_VERSION = \([0-9.]*\);.*/\1/p' Barg.xcodeproj/project.pbxproj | head -1)
    if git rev-parse -q --verify "refs/tags/v$planned" >/dev/null || git ls-remote --exit-code --tags origin "v$planned" >/dev/null; then
        echo "v$planned is already released: bump MARKETING_VERSION in Xcode first"; exit 1
    fi
fi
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
zip="build/Barg-$version-mac.zip"
rm -f "$zip"
ditto -c -k --keepParent "$app" "$zip"
echo "$zip"

if [[ -n "${PUBLISH:-}" ]]; then
    tag="v$version"
    (cd build && shasum -a 256 "${zip:t}" > "${zip:t}.sha256")
    notes=build/release-notes.md
    cat > "$notes" <<NOTES
**Barg $version**: turns Persian PDF books (scanned or digital) into right-to-left EPUBs you can read in Apple Books or any e-reader.

### Install
1. Download **${zip:t}** below and open it.
2. Drag **Barg** to your Applications folder and open it. The app is signed and notarized by Apple.
3. On first launch Barg downloads its reading model (about 20 MB) after you accept the model's licence.

Needs a Mac with Apple Silicon (M1 or later) and macOS 15 or later. Everything runs on your Mac; books are never uploaded.

### Good to know
- Results are best on clean, printed, single-column books. Expect occasional misread words, and check footnotes and tables.
- The reading model (Bina 0.4 Microscopy by Reza2kn) is licensed CC BY-NC 4.0: free for non-commercial use.
NOTES
    gh release create "$tag" "$zip" "$zip.sha256" --target "$(git rev-parse HEAD)" \
        --title "Barg $version" --notes-file "$notes"
    echo "published $(gh release view "$tag" --json url -q .url)"
fi
