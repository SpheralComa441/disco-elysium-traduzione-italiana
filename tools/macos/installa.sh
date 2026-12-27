#!/bin/bash
set -euo pipefail

if [[ $# -lt 1 || $# -gt 3 || "$1" == --help ]]; then
    printf '%s\n' 'Uso: tools/macos/installa.sh <traduzione_cmd.zip> [disco.app] [copia tradotta.app]'
    if [[ $# -eq 1 && "$1" == --help ]]; then exit 0; fi
    exit 2
fi

archive=$1
original=${2:-"$HOME/Library/Application Support/Steam/steamapps/common/Disco Elysium/disco.app"}
destination=${3:-"$HOME/Downloads/Disco Elysium ITA.app"}
script_dir=$(cd "$(dirname "$0")" && pwd -P)

if [[ $(uname -s) != Darwin ]] || ! command -v dotnet >/dev/null 2>&1; then
    printf '%s\n' 'Servono macOS e il compilatore .NET SDK 10.' >&2
    exit 1
fi
if [[ ! -f "$archive" || ! -d "$original/Contents/Resources/Data/StreamingAssets/AssetBundles/OSX" ]]; then
    printf '%s\n' 'Indica lo ZIP _cmd.zip della traduzione e una copia nativa macOS di disco.app.' >&2
    exit 1
fi

original=$(cd "$original" && pwd -P)
parent=$(cd "$(dirname "$destination")" && pwd -P)
destination="$parent/$(basename "$destination")"
if [[ "$destination" == "$original" || "$parent/" == "$original/"* ||
      -e "$destination" || -L "$destination" || "$destination" != *.app ]]; then
    printf '%s\n' 'Indica il percorso di una nuova app fuori dalla cartella del gioco originale.' >&2
    exit 1
fi

lock="$destination.installazione"
if ! mkdir "$lock"; then
    printf '%s\n' 'La destinazione è già in uso per un’altra installazione.' >&2
    exit 1
fi
stage=
cleanup() {
    if [[ -n "$stage" ]]; then rm -rf "$stage"; fi
    rmdir "$lock"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
stage=$(mktemp -d "$parent/.disco-ita.XXXXXX")
staged_app="$stage/$(basename "$destination")"

dotnet build "$script_dir/DiscoItaMac.csproj" -c Release \
    --artifacts-path "$stage/build" --output "$stage/compiler" -p:UseSharedCompilation=false
dotnet "$stage/compiler/DiscoItaMac.dll" "$original" "$archive" "$stage/dati" "$stage/patch"

cp -cR "$original" "$staged_app"
cp -R "$stage/patch/." "$staged_app/Contents/Resources/Data/"
# Alcune librerie della build Steam richiedono una firma locale insieme all'app.
codesign --force --deep --sign - "$staged_app"
codesign --verify --deep --strict "$staged_app"
if [[ -e "$destination" || -L "$destination" ]]; then
    printf '%s\n' 'La destinazione esiste già.' >&2
    exit 1
fi
mv "$staged_app" "$destination"
printf '\nApri %s e scegli Italiano nelle opzioni di lingua.\n' "$destination"
