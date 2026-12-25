#!/usr/bin/env bash
# Builds ggrs_ffi, the native library TF.EX (the netplay mod) uses, for the browser:
# vendor/netplay/ggrs_ffi.a, linked into the app with netplay/tfnet.js (see docs/MULTIPLAYER.md).
#
# Sources: Fcornaire/ggrs-ffi and Fcornaire/ggrs (TF.EX's forks), at pinned commits, with
# netplay/ggrs-ffi.patch and netplay/ggrs.patch. matchbox_socket is replaced by
# netplay/matchbox-browser (WebRTC done by the page). Needs the Rust toolchain from
# tools/install-rust.sh (nightly: the standard library is rebuilt with thread support so it can
# link into the threaded WebAssembly module).
set -euo pipefail
cd "$(dirname "$0")/.."
ROOT="$PWD"
GGRS_FFI_COMMIT=2faa81cccce6e7ebec9ec6b7adb882418bacf0b4
GGRS_COMMIT=c510c22e66a35786599a58c15d189bffb4a46dae
# ggrs-ffi releases a TF.EX release may bundle while the browser keeps building GGRS_FFI_COMMIT above (checked by hand: the same
# entry points, the transport changes only in code the browser replaces). tools/update-tfex.py adopts a TF.EX that bundles one of
# these. v3.0.1 (2f8a45a, matchbox 0.15 / SCTP fix; v3.0.0's several local handles are in our patch): TF.EX v0.28.1, v0.29.0, v0.29.1.
# v3.1.0 (836bbef: rtc 0.21.4, a transport the browser replaces; one new entry point, netplay_logs, which TF.EX v0.34.1 calls only
# if present (NativeLog: EntryPointNotFoundException turns it off), so the browser leaves it out): TF.EX v0.34.1 to v0.36.1.
GGRS_FFI_ACCEPTED="2f8a45a3c85b706fb19b6f1814f76d65182d05e1 836bbefb3007a27b5c03da7e09577e1f6ed89e7f"
# A nightly on LLVM 19, like Emscripten 3.1.56: newer LLVMs tag objects with WebAssembly features
# (bulk-memory-opt, call-indirect-overlong) that its wasm-opt doesn't know.
RUST_TOOLCHAIN=nightly-2025-02-01
# NETPLAY_SRC / NETPLAY_OUT build somewhere else (e.g. a scratch copy, linked with build.sh's
# MSBUILD_ARGS=-p:NetplayDir=<NETPLAY_OUT>), leaving vendor/ as it is.
SRC=${NETPLAY_SRC:-vendor/netplay-src}
OUT=${NETPLAY_OUT:-vendor/netplay}

want="$RUST_TOOLCHAIN $GGRS_FFI_COMMIT $GGRS_COMMIT $(cat netplay/*.patch netplay/ggrs-ffi.Cargo.lock netplay/matchbox-browser/Cargo.toml netplay/matchbox-browser/src/*.rs tools/build-netplay.sh tools/emenv.sh | shasum -a 256 | cut -c1-16)"
[ -f "$OUT/ggrs_ffi.a" ] && [ "$(cat "$OUT/.stamp" 2>/dev/null)" = "$want" ] && exit 0

fetch() { # repo dir commit patch
	rm -rf "$SRC/$2"
	git init -q "$SRC/$2"
	git -C "$SRC/$2" remote add origin "https://github.com/$1"
	git -C "$SRC/$2" fetch -q --depth 1 origin "$3"
	git -C "$SRC/$2" checkout -q FETCH_HEAD
	patch -d "$SRC/$2" -p1 --forward < "$4"
}
mkdir -p "$SRC" "$OUT"
SRC_ABS=$(cd "$SRC" && pwd)
fetch Fcornaire/ggrs ggrs $GGRS_COMMIT netplay/ggrs.patch
fetch Fcornaire/ggrs-ffi ggrs-ffi $GGRS_FFI_COMMIT netplay/ggrs-ffi.patch

source tools/rustenv.sh
source tools/emenv.sh
# Build scripts link for the host; on macOS without an accepted Xcode license, the Command Line
# Tools still work.
if [ "$(uname)" = Darwin ] && [ -d /Library/Developer/CommandLineTools ] && ! cc -x c /dev/null -o /dev/null 2>/dev/null; then
	export DEVELOPER_DIR=/Library/Developer/CommandLineTools
fi
export RUSTFLAGS="-C target-feature=+atomics,+bulk-memory,+mutable-globals -C panic=abort"
(
	cd "$SRC/ggrs-ffi/core"
	rustup toolchain list | grep -q "^$RUST_TOOLCHAIN" || rustup toolchain install $RUST_TOOLCHAIN --profile minimal --component rust-src
	patches=(--config "patch.crates-io.matchbox_socket.path=\"$ROOT/netplay/matchbox-browser\""
		--config "patch.'https://github.com/Fcornaire/ggrs'.ggrs.path=\"$SRC_ABS/ggrs\"")
	# Exactly the crate versions in netplay/ggrs-ffi.Cargo.lock (built and tested with), not whatever
	# is newest on crates.io at build time. To update it: rm Cargo.lock; cargo +$RUST_TOOLCHAIN
	# generate-lockfile with the patches below; cargo update -p uuid --precise 1.18.1 (a version this
	# older compiler supports; the GGRS fork only declares a newer one); copy it back.
	cp "$ROOT/netplay/ggrs-ffi.Cargo.lock" Cargo.lock
	cargo +$RUST_TOOLCHAIN rustc --release --locked --target wasm32-unknown-emscripten --ignore-rust-version \
		-Zbuild-std=std,panic_abort --crate-type staticlib "${patches[@]}"
)
# The archive's name is the P/Invoke library name TF.EX uses ("ggrs_ffi").
cp "$SRC/ggrs-ffi/core/target/wasm32-unknown-emscripten/release/libggrs_ffi.a" "$OUT/ggrs_ffi.a"
echo "$want" > "$OUT/.stamp"
echo "Built $OUT/ggrs_ffi.a"
