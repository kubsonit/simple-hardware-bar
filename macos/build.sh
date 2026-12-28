#!/bin/sh
# Builds "Simple Hardware Bar.app" and its installer in macos/build. Needs only Apple's command line tools: xcode-select --install
set -e
cd "$(dirname "$0")"
app="build/root/Simple Hardware Bar.app"
rm -rf build
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
cp Info.plist "$app/Contents/"
cp AppIcon.icns "$app/Contents/Resources/"
clang -fobjc-arc -O2 -Wall -Wno-multichar -arch arm64 -mmacosx-version-min=13.0 SimpleHardwareBar.m -o "$app/Contents/MacOS/SimpleHardwareBar" \
    -framework AppKit -framework IOKit -framework Metal -framework ServiceManagement -framework SystemConfiguration -framework UserNotifications -lIOReport
# In /Applications the files belong to the administrator, so everyone must be allowed to read them.
chmod -R u=rwX,go=rX build/root
xattr -cr build/root
# "-" signs for local use. With an Apple Developer ID: SIGN="Developer ID Application: ..." ./build.sh
codesign --force --options runtime --sign "${SIGN:--}" "$app"
"$app/Contents/MacOS/SimpleHardwareBar" --dump > build/readings.txt || { cat build/readings.txt; exit 1; }
cat build/readings.txt

version=$(/usr/libexec/PlistBuddy -c 'Print CFBundleShortVersionString' Info.plist)
pkgbuild --analyze --root build/root build/component.plist
/usr/libexec/PlistBuddy -c 'Set :0:BundleIsRelocatable false' build/component.plist
chmod +x installer/scripts/*
pkgbuild --root build/root --component-plist build/component.plist --install-location /Applications --scripts installer/scripts \
    --identifier io.github.kubsonit.simple-hardware-bar --version "$version" build/app.pkg
productbuild --distribution installer/distribution.xml --package-path build "build/SimpleHardwareBar-$version.pkg"
rm -rf build/root build/app.pkg build/component.plist # a second copy of the program would confuse macOS
echo "Ready: macos/build/SimpleHardwareBar-$version.pkg"
