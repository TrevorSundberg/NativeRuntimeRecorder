#!/usr/bin/env bash
# Makes the test recordings: a moving square in front of a pattern, and its depth video in Native Runtime Recorder's format
# (half size, luma 16 none, 32 far ... 235 near). Needs ffmpeg with libvpx.
set -euo pipefail
cd "$(dirname "$0")/fixtures"
make() { # name width height seconds
  local name=$1 w=$2 h=$3 seconds=$4 dw=$(($2 / 2)) dh=$(($3 / 2)) s=$(($2 / 8)) speed=$(($2 * 3 / 8))
  ffmpeg -loglevel error -y -f lavfi -i "testsrc2=size=${w}x${h}:rate=30:duration=${seconds}" -f lavfi -i "color=c=white:size=${s}x${s}:rate=30" \
    -filter_complex "[0][1]overlay=x='mod(t*${speed}*2,${w}-${s}*2)':y=${h}*7/18:shortest=1" \
    -c:v libvpx-vp9 -g 30 -keyint_min 30 -b:v $((w * h * 30 / 1000 / 5))k -deadline realtime -cpu-used 8 -pix_fmt yuv420p "${name}.webm"
  ffmpeg -loglevel error -y -f lavfi -i "color=c=black:size=${dw}x${dh}:rate=30:duration=${seconds},format=yuv420p" \
    -vf "geq=lum='if(between(X,mod(T*${speed},${dw}-${s}),mod(T*${speed},${dw}-${s})+${s}/2-1)*between(Y,${dh}*7/18,${dh}*7/18+${s}/2-1),200,if(lt(X,4),16,40))':cb=128:cr=128" \
    -c:v libvpx-vp9 -g 30 -keyint_min 30 -b:v $((dw * dh * 30 / 1000 / 10))k -deadline realtime -cpu-used 8 -pix_fmt yuv420p \
    -metadata DEPTH_FORMAT=log-distance-v1 -metadata DEPTH_NEAR=0.5 -metadata DEPTH_FAR=1000 "${name}.depth.webm"
}
make clip 640 360 3
make clip1080 1920 1080 2
ls -la
