#!/bin/sh
# The project's git history, the same on every machine of the films; one file is left changed for the git panel.
set -e
git init -q
git add package.json build.sh server.js public scripts && git commit -qm 'Shop: server and build'
git add src test && git commit -qm 'Cart: the last discount wins'
git switch -qc sale-banner 2>/dev/null || git checkout -qb sale-banner
sed -i 's/Free shipping over \$50/Winter sale: 20% off mugs/' public/index.html
