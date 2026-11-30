#!/usr/bin/env bash
# Shared Talavine Code release artifact names. Source this file; do not execute it.
# One VERSION is the version of every platform artifact for that release.
#
# This repository builds the Mac disk image. The signed Windows installer
# (TalavineCode-Setup-x64-$VERSION.exe) is packaged by the private SwarmMarshal
# release tools and published to the GitHub release. Pass that same VERSION here
# so the Mac artifact is not left on an older number.
#
# The website feed in SwarmMarshal (TalavineCodeRelease.ValidateMacAndMap) still
# requires the previous filename SwarmCode-macos-arm64-$VERSION.dmg and the feed
# name SwarmCode-latest.json. A publish that uses the names below has to update
# that check in the same change, or the site will reject the disk image.
: "${VERSION:?Set VERSION to an exact x.y.z release version}"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
talavine_code_mac_dmg="TalavineCode-macos-arm64-${VERSION}.dmg"
talavine_code_mac_install="TalavineCode-install-macos-${VERSION}.sh"
talavine_code_windows_setup="TalavineCode-Setup-x64-${VERSION}.exe"
