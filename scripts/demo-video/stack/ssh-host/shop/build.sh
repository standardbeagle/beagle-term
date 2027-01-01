#!/bin/sh
n=1500
i=1
rm -rf dist && mkdir dist
while [ $i -le $n ]; do
  printf "[%3d/%d] compiling src/module-%03d.ts\n" $i $n $i
  echo "export default $i;" > "dist/module-$(printf %04d $i).js"
  i=$((i + 1))
  sleep 0.2
done
echo "build done"
