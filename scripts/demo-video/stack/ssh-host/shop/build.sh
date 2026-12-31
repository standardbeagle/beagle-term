#!/bin/sh
n=1500
i=1
while [ $i -le $n ]; do
  printf "[%3d/%d] compiling src/module-%03d.ts\n" $i $n $i
  i=$((i + 1))
  sleep 0.2
done
echo "build done"
