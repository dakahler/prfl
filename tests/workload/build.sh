#!/bin/sh
# Builds the test workload on macOS or Linux and prints the path of the program.
# Set CC to use a compiler other than the default.
set -eu

folder=$(cd "$(dirname "$0")" && pwd)
mkdir -p "$folder/bin"
"${CC:-cc}" -O1 -g -fno-omit-frame-pointer "$folder/workload.c" -o "$folder/bin/workload"
echo "$folder/bin/workload"
