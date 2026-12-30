#!/bin/zsh
# Builds Barg for testers: mac/build/Barg-<version>-mac.zip
#
#   mac/Scripts/build-release.sh
#       Archives with Xcode's automatic signing for your team, signs with the team's
#       cloud-managed Developer ID certificate, notarizes through the Xcode account and
#       staples the ticket. Needs the team signed in under Xcode → Settings → Accounts.
#       The team ID comes from BARG_TEAM_ID or mac/Config/Signing.local.xcconfig.
#   PUBLISH=1 mac/Scripts/build-release.sh
#       The same, then publishes GitHub release v<version> (tagging the current commit) with
#       gh: the Mac zip, the Windows installer of the same version, and the feeds that installed
#       copies on both update from. Every release needs both apps, because installed copies look
#       only at the latest one. Refuses unless the tree is clean, the commit is pushed, the tag
#       is new (bump MARKETING_VERSION in Xcode and <Version> in windows/Barg/Barg.csproj),
#       releases/<version>.md says what's new, the installer is in windows/artifacts, and the
#       update key is in the login keychain (see docs/DEVELOPMENT.md).
#   ADHOC=1 mac/Scripts/build-release.sh
#       Ad-hoc signed, not notarized, for anyone without the team: testers then need
#       System Settings → Privacy & Security → Open Anyway (see README).
set -euo pipefail
cd "${0:A:h}/.."
mkdir -p build
packages=(-clonedSourcePackagesDirPath build/SourcePackages)  # where make-appcasts.sh finds Sparkle's tools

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
    changes="../releases/$planned.md"
    [[ -s "$changes" ]] || { echo "write what's new in releases/$planned.md first: it's shown in the update windows too"; exit 1; }
    setup="../windows/artifacts/Barg-$planned-windows-setup.exe"
    [[ -f "$setup" ]] || { echo "build the Windows installer (windows/Scripts/build-release.ps1) and copy it to ${setup#../} first"; exit 1; }
    # Installed copies trust only this key: a release signed with another could never update them.
    xcodebuild -resolvePackageDependencies -project Barg.xcodeproj -scheme Barg $packages > /dev/null
    key=$(build/SourcePackages/artifacts/sparkle/Sparkle/bin/generate_keys --account barg -p) \
        || { echo "Barg's update key isn't in the login keychain: import your backup (see docs/DEVELOPMENT.md)"; exit 1; }
    for file in Barg/Info.plist ../windows/Barg/Updates.cs; do
        grep -qF "$key" "$file" || { echo "the update key in the keychain isn't the one in $file"; exit 1; }
    done
fi
log=build/release.log
: > "$log"

if [[ -n "${ADHOC:-}" ]]; then
    derived=build/DerivedData
    xcodebuild -project Barg.xcodeproj -scheme Barg $packages -configuration Release -derivedDataPath "$derived" \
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
    xcodebuild -project Barg.xcodeproj -scheme Barg $packages -configuration Release -archivePath "$archive" \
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
    Scripts/make-appcasts.sh "$version" "$zip" "$setup" "$changes"
    assets=("$zip" "$setup")
    for file in $assets; do (cd "${file:h}" && shasum -a 256 "${file:t}") > "build/${file:t}.sha256"; done
    notes=build/release-notes.md
    cat > "$notes" <<NOTES
**Barg $version** turns Persian PDF books, scanned or digital, into right-to-left EPUBs you can read in Apple Books or any e-reader, on Mac and Windows.

### What's new
$(cat "$changes")

### Install on Mac
1. Download **${zip:t}** below and open it.
2. Drag **Barg** to your Applications folder and open it. The app is signed and notarized by Apple.

You need a Mac with Apple Silicon (M1 or later) and macOS 15 or later.

### Install on Windows
1. Download **${setup:t}** below and open it. It updates an earlier Barg in place.
2. The installer isn't signed yet, so Windows says **"Windows protected your PC"**. Click **More info**, then **Run anyway**.
3. Follow the steps, then open Barg from the Start menu.

Barg is made for Windows 11; Windows 10 (version 1809 or later) should work too.

The first time you open Barg, it asks you to choose a reading model and downloads it after you accept the model's licence. Everything happens on your computer, and your books are never uploaded. Credits for everything Barg uses are in [NOTICE.md](https://github.com/sallar/barg/blob/main/NOTICE.md).

### SHA-256
\`\`\`
$(cat build/${^assets:t}.sha256)
\`\`\`
NOTES
    # gh keeps the release a draft until every file is uploaded, so the feeds never point at a missing one.
    gh release create "$tag" $assets build/${^assets:t}.sha256 build/appcasts/appcast.xml build/appcasts/appcast-windows.xml \
        --target "$(git rev-parse HEAD)" --title "Barg $version for Mac and Windows" --notes-file "$notes"
    echo "published $(gh release view "$tag" --json url -q .url)"
fi
