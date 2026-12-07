#!/bin/bash
# Builds src/deghost.wasm: IndexNode's ghost-read files (linked by wasm/DeghostWasm.csproj) through NativeAOT-LLVM, then relinks the objects
# as a wasm32-wasip1 core module (the toolchain itself only emits WASI P2 components, which workerd cannot load).
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
cd "$here/wasm"
rm -rf obj/Release/net10.0/wasi-wasm/native   # ILC is not always re-run after a source change
dotnet build -c Release 2>&1 | grep -E "error CS|warning IL[0-9]+:" | sort -u || true   # the component link at the end fails (expected): its objects and link.rsp are what we use
rsp=obj/Release/net10.0/wasi-wasm/native/link.rsp
test -f "$rsp"
sdk=$(ls -d "$HOME"/.wasi-sdk/wasi-sdk-* | sort -V | tail -1)
grep -v -E '^-target|component-type|^-g3|^-o ' "$rsp" > obj/link-p1.rsp
"$sdk/bin/clang++" @obj/link-p1.rsp -target wasm32-wasip1 -mexec-model=reactor -O2 -Wl,--strip-debug \
  -Wl,--export=dg_ready -Wl,--export=dg_fetch_done -Wl,--export=dg_alloc -Wl,--export=dg_free -Wl,--export=_initialize \
  -o "$here/src/deghost.wasm" 2>&1 | grep -v "undefined symbol" || true
opt="$here/node_modules/.bin/wasm-opt"; if [ -x "$opt" ]; then "$opt" -Oz --all-features "$here/src/deghost.wasm" -o "$here/src/deghost.wasm"; else echo "no wasm-opt (npm i in workers/deghost-wasm): module left unoptimised"; fi
ls -l "$here/src/deghost.wasm"; echo "gzip: $(gzip -9c "$here/src/deghost.wasm" | wc -c)"
