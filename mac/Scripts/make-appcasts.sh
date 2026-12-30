#!/bin/zsh
# Makes the two feeds that tell installed copies of Barg about a release, in mac/build/appcasts:
# appcast.xml for the Mac (Sparkle) and appcast-windows.xml for Windows (WinSparkle). Both are
# attached to the GitHub release, where installed copies look for them at
# https://github.com/sallar/barg/releases/latest/download/. build-release.sh runs this.
#
#   mac/Scripts/make-appcasts.sh <version> <mac zip> <windows setup.exe> <notes.md>
#
# Both files are signed with Barg's update key, in the login keychain under the account "barg";
# KEY_FILE signs with a key from a file instead, for testing. Uploads nothing, but GitHub's API
# turns the notes into HTML.
set -euo pipefail
version=$1 zip=${2:A} setup=${3:A} notes=${4:A}
cd "${0:A:h}/.."
tools=build/SourcePackages/artifacts/sparkle/Sparkle/bin  # from the Sparkle package the app links
key=(--account barg)
[[ -z "${KEY_FILE:-}" ]] || key=(--ed-key-file "$KEY_FILE")
downloads="https://github.com/sallar/barg/releases/download/v$version"

folder=build/appcasts
rm -rf "$folder"
mkdir -p "$folder/mac"
html=$(gh api markdown -F text=@"$notes")

# generate_appcast describes every archive in a folder, with the notes in the file of the same name.
cp "$zip" "$folder/mac/"
print -r -- "$html" > "$folder/mac/${zip:t:r}.html"
"$tools/generate_appcast" $key --download-url-prefix "$downloads/" --embed-release-notes -o "$folder/appcast.xml" "$folder/mac"

# It only reads Mac apps, so the Windows feed is written here. sparkle:version must be the <Version>
# in Barg.csproj. The installer shows its progress, and opens Barg again (see Barg.iss).
signature=$("$tools/sign_update" $key "$setup")
cat > "$folder/appcast-windows.xml" <<XML
<?xml version="1.0" encoding="utf-8"?>
<rss version="2.0" xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle">
    <channel>
        <title>Barg</title>
        <item>
            <title>$version</title>
            <pubDate>$(LC_ALL=C date '+%a, %d %b %Y %H:%M:%S %z')</pubDate>
            <sparkle:version>$version</sparkle:version>
            <sparkle:minimumSystemVersion>10.0.17763</sparkle:minimumSystemVersion>
            <description><![CDATA[<style>body { font: 14px "Segoe UI", sans-serif; }</style>
$html]]></description>
            <enclosure url="$downloads/${setup:t}" sparkle:os="windows" sparkle:installerArguments="/SILENT /SP- /relaunch=1" type="application/octet-stream" $signature/>
        </item>
    </channel>
</rss>
XML
xmllint --noout "$folder/appcast.xml" "$folder/appcast-windows.xml"
echo "$folder/appcast.xml $folder/appcast-windows.xml"
