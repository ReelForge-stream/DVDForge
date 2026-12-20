#!/usr/bin/env bash
# Cross-compiles dvdauthor.exe and spumux.exe for 64-bit Windows on Linux (mingw-w64), statically linked against
# zlib, libpng, libxml2 and FreeType: two .exe files that need only DLLs Windows already has.
#
#   sudo apt-get install mingw-w64 autoconf automake libtool pkg-config gettext flex bison cmake
#   build/dvdauthor/build-windows.sh out/tools
#
# dvdauthor 0.7.2 needs small changes for Windows (windows.patch): libxml2 through pkg-config, no langinfo.h,
# Windows' mkdir and fsync, winsock2.h for byte order, and binary stdin/stdout in spumux. Everything is linked with
# mingw's binmode.o, so every file is opened in binary mode (text mode would corrupt the video).
set -euo pipefail
OUT=$(realpath -m "${1:-out/tools}")
HERE=$(cd "$(dirname "$0")" && pwd)
WORK=${WORK:-$(mktemp -d)}
HOST=x86_64-w64-mingw32
PREFIX=$WORK/prefix
SRC=$WORK/src
JOBS=$(nproc)
mkdir -p "$OUT" "$PREFIX/lib/pkgconfig" "$SRC" "$WORK/bin"
export PKG_CONFIG_LIBDIR=$PREFIX/lib/pkgconfig PKG_CONFIG_PATH=$PREFIX/lib/pkgconfig

fetch() { # repo tag dir
  [[ -d $SRC/$3 ]] || git clone -q --depth 1 --branch "$2" "https://github.com/$1.git" "$SRC/$3"
}
fetch madler/zlib v1.3.1 zlib
fetch pnggroup/libpng v1.6.44 libpng
fetch GNOME/libxml2 v2.13.5 libxml2
fetch freetype/freetype VER-2-13-3 freetype
fetch ldo/dvdauthor 0.7.2 dvdauthor

echo "== zlib"
cd "$SRC/zlib"
make -f win32/Makefile.gcc PREFIX=$HOST- -j"$JOBS" libz.a >/dev/null
install -D -m644 libz.a "$PREFIX/lib/libz.a"
install -D -m644 zlib.h "$PREFIX/include/zlib.h"
install -D -m644 zconf.h "$PREFIX/include/zconf.h"
printf 'prefix=%s\nlibdir=${prefix}/lib\nincludedir=${prefix}/include\nName: zlib\nDescription: zlib\nVersion: 1.3.1\nLibs: -L${libdir} -lz\nCflags: -I${includedir}\n' \
  "$PREFIX" > "$PREFIX/lib/pkgconfig/zlib.pc"

echo "== libpng"
cd "$SRC/libpng"
./configure --host=$HOST --prefix="$PREFIX" --disable-shared --enable-static \
  CPPFLAGS="-I$PREFIX/include" LDFLAGS="-L$PREFIX/lib" >/dev/null
make -j"$JOBS" >/dev/null && make install >/dev/null

echo "== libxml2"
cd "$SRC/libxml2"
[[ -f configure ]] || NOCONFIGURE=1 ./autogen.sh >/dev/null 2>&1
./configure --host=$HOST --prefix="$PREFIX" --disable-shared --enable-static \
  --without-python --without-lzma --without-iconv --without-icu --without-http --without-ftp \
  --without-threads --without-modules --with-zlib="$PREFIX" >/dev/null
make -j"$JOBS" >/dev/null && make install >/dev/null

echo "== FreeType"
cmake -S "$SRC/freetype" -B "$SRC/freetype/build" -DCMAKE_SYSTEM_NAME=Windows \
  -DCMAKE_C_COMPILER=$HOST-gcc -DCMAKE_RC_COMPILER=$HOST-windres -DCMAKE_INSTALL_PREFIX="$PREFIX" \
  -DBUILD_SHARED_LIBS=OFF -DFT_DISABLE_ZLIB=ON -DFT_DISABLE_BZIP2=ON -DFT_DISABLE_PNG=ON \
  -DFT_DISABLE_HARFBUZZ=ON -DFT_DISABLE_BROTLI=ON >/dev/null
cmake --build "$SRC/freetype/build" -j"$JOBS" --target install >/dev/null
# dvdauthor's configure asks freetype-config
cat > "$WORK/bin/freetype-config" <<EOF
#!/bin/sh
for a in "\$@"; do
  case "\$a" in
    --cflags) echo "-I$PREFIX/include/freetype2" ;;
    --libs) echo "-L$PREFIX/lib -lfreetype" ;;
  esac
done
EOF
chmod +x "$WORK/bin/freetype-config"

echo "== dvdauthor"
cd "$SRC/dvdauthor"
git apply "$HERE/windows.patch"
mkdir -p autotools && cp /usr/share/gettext/config.rpath autotools/
autoreconf -fi >/dev/null 2>&1
PATH="$WORK/bin:$PATH" ./configure --host=$HOST --prefix="$PREFIX" --disable-dvdunauthor \
  CPPFLAGS="-I$PREFIX/include -DLIBXML_STATIC" LDFLAGS="-L$PREFIX/lib -static -static-libgcc" \
  LIBS="-lz -lws2_32" >/dev/null
make -C src -j"$JOBS" dvdauthor.exe spumux.exe \
  LDFLAGS="-L$PREFIX/lib -static -static-libgcc /usr/$HOST/lib/binmode.o" LIBS="-lz -lws2_32" >/dev/null
$HOST-strip src/dvdauthor.exe src/spumux.exe
cp src/dvdauthor.exe src/spumux.exe "$OUT/"
cp COPYING "$OUT/dvdauthor-COPYING.txt"
for f in dvdauthor.exe spumux.exe; do
  echo "$f needs: $($HOST-objdump -p "$OUT/$f" | sed -n 's/.*DLL Name: //p' | sort -u | tr '\n' ' ')"
done
