#!/usr/bin/env bash
set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
product="${1:-"$root/build/product"}"
mkdir -p "$product"
product="$(cd -- "$product" && pwd -P)"

checkout() {
    local name="$1" key="$2" sha
    sha="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))[sys.argv[2]])' "$root/ci/product-refs.json" "$key")"
    [[ "$sha" =~ ^[0-9a-f]{40}$ ]]
    if [[ ! -d "$product/$key/.git" ]]; then
        git clone --no-checkout "https://github.com/vaphe1ka/$name.git" "$product/$key"
    fi
    git -C "$product/$key" fetch origin "$sha"
    git -C "$product/$key" checkout --detach "$sha"
}

checkout LOCUS game
checkout LOCUS-Converter converter
cmake -S "$product/game" -B "$product/game-build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DLOCUS_BUILD_APP=OFF -DLOCUS_BUILD_TESTS=ON
cmake --build "$product/game-build" --target locus_osu_set_tests --parallel 2
cmake -S "$product/converter" -B "$product/converter-build" -G Ninja -DCMAKE_BUILD_TYPE=Release \
    -DFETCHCONTENT_SOURCE_DIR_LOCUS_SDK="$product/game"
cmake --build "$product/converter-build" --target locus-convert --parallel 2
python3 "$root/ci/product_fixture.py" "$product"
"$product/converter-build/locus-convert" convert "$product/source.osz" "$product/export.locuspack"
"$product/game-build/locus_osu_set_tests" "$product/export.locuspack" "$product/client.replay" > "$product/client-perfect.txt"
