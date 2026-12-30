#!/bin/sh
# zig cc as FFmpeg's compiler, with the two places where it is stricter than gcc smoothed over:
#  - FFmpeg's mingw configure adds a few linker flags meant for executables that zig's linker
#    driver refuses; they are irrelevant for static libraries;
#  - configure passes a library's .a file on compile-only (-c) command lines too; gcc ignores it there,
#    zig treats it as a second input and fails.
# Three files of FFmpeg call the shim in place of one function or a few, by a name given here, so that its limits hold there
# too (see thumbvideo.c); FFmpeg's source stays as released:
#  - demux.c opens decoders itself, to probe streams: tv_probe_open2 sets their pixel limit;
#  - mov.c allocates tables of the size the file declares: tv_table_* add them up over all tracks; it then
#    compares all tracks with each other: tv_configure_buffers leaves that out when there is too much to compare;
#  - libdav1d.c opens dav1d: tv_dav1d_open counts the pictures it decodes.
compile_only=0
for arg in "$@"; do [ "$arg" = "-c" ] && compile_only=1; done
for arg in "$@"; do
  shift
  case "$arg" in
    -Wl,--pic-executable*|-Wl,--image-base*|-Wl,--nxcompat*) ;;
    */libavformat/demux.c) set -- "$@" "$arg" -Davcodec_open2=tv_probe_open2 ;;
    */libavformat/mov.c) set -- "$@" "$arg" -Dav_malloc_array=tv_table_malloc_array -Dav_calloc=tv_table_calloc \
      -Dav_realloc_array=tv_table_realloc_array -Dav_reallocp_array=tv_table_reallocp_array -Dav_fast_realloc=tv_table_fast_realloc \
      -Dff_configure_buffers_for_index=tv_configure_buffers ;;
    */libavcodec/libdav1d.c) set -- "$@" "$arg" -Ddav1d_open=tv_dav1d_open ;;
    *.a) [ "$compile_only" = 1 ] || set -- "$@" "$arg" ;;
    *) set -- "$@" "$arg" ;;
  esac
done
exec zig cc -target "$TV_ZIG_TARGET" "$@"
