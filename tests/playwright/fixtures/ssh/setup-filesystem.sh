#!/usr/bin/env bash
# Creates a comprehensive test filesystem under /home/testuser/testdata.
# Run inside the Docker container as root (entrypoint calls this).
# Covers: permissions, symlinks, loops, empty files/dirs, large files,
# special characters, deep nesting, various file types.

set -e

BASE=/home/testuser/testdata
rm -rf "$BASE"
mkdir -p "$BASE"

# ── Permissions ──────────────────────────────────────────────────────────
P="$BASE/permissions"
mkdir -p "$P"

touch "$P/readable.txt"    && chmod 444 "$P/readable.txt"
echo "writable content" > "$P/writable.txt" && chmod 666 "$P/writable.txt"
echo "#!/bin/bash\necho hello" > "$P/executable.sh" && chmod 755 "$P/executable.sh"
touch "$P/no-access.txt"   && chmod 000 "$P/no-access.txt"
touch "$P/setuid-file"     && chmod 4755 "$P/setuid-file"
touch "$P/setgid-file"     && chmod 2755 "$P/setgid-file"
touch "$P/sticky-file"     && chmod 1755 "$P/sticky-file"
mkdir "$P/no-read-dir"     && chmod 333 "$P/no-read-dir"
mkdir "$P/no-exec-dir"     && chmod 644 "$P/no-exec-dir"
mkdir "$P/no-write-dir"    && chmod 555 "$P/no-write-dir"
touch "$P/no-read-dir/hidden.txt"

# owner-only files
touch "$P/owner-only.txt" && chmod 700 "$P/owner-only.txt"
touch "$P/group-read.txt" && chmod 740 "$P/group-read.txt"

# ── Empty files and directories ──────────────────────────────────────────
E="$BASE/empty"
mkdir -p "$E/nested-empty/level1/level2/level3"
touch "$E/zero-bytes.txt"
touch "$E/.hidden-empty"
mkdir "$E/empty-dir"

# ── File sizes ───────────────────────────────────────────────────────────
S="$BASE/sizes"
mkdir -p "$S"

echo -n "x" > "$S/1-byte.txt"
dd if=/dev/urandom of="$S/1kb.bin" bs=1024 count=1 2>/dev/null
dd if=/dev/urandom of="$S/100kb.bin" bs=1024 count=100 2>/dev/null
dd if=/dev/urandom of="$S/1mb.bin" bs=1024 count=1024 2>/dev/null
dd if=/dev/zero of="$S/10mb-zeros.bin" bs=1024 count=10240 2>/dev/null

# ── Symlinks ─────────────────────────────────────────────────────────────
L="$BASE/links"
mkdir -p "$L/target-dir"
echo "link target" > "$L/target-dir/target-file.txt"

ln -s "$L/target-dir/target-file.txt" "$L/valid-symlink"
ln -s "$L/target-dir" "$L/dir-symlink"
ln -s "/nonexistent/path/nowhere" "$L/broken-symlink"
ln -s "$L/valid-symlink" "$L/chain-link-1"
ln -s "$L/chain-link-1" "$L/chain-link-2"

# Symlink loops
ln -s "$L/loop-b" "$L/loop-a"
ln -s "$L/loop-a" "$L/loop-b"

# Relative symlinks
mkdir -p "$L/relative"
echo "relative target" > "$L/relative/source.txt"
cd "$L/relative" && ln -s source.txt rel-link && cd /

# Hardlinks
echo "hardlink content" > "$L/hardlink-original.txt"
ln "$L/hardlink-original.txt" "$L/hardlink-copy.txt"

# ── Special characters in names ──────────────────────────────────────────
SC="$BASE/special-chars"
mkdir -p "$SC"

touch "$SC/file with spaces.txt"
touch "$SC/file	with	tabs.txt"
touch "$SC/file'with'quotes.txt"
touch "$SC/file\"with\"doublequotes.txt"
touch "$SC/file(with)parens.txt"
touch "$SC/file[with]brackets.txt"
touch "$SC/file{with}braces.txt"
touch "$SC/file#hash.txt"
touch "$SC/file@at.txt"
touch "$SC/file!bang.txt"
touch "$SC/file\$dollar.txt"
touch "$SC/file%percent.txt"
touch "$SC/file&ampersand.txt"
touch "$SC/file=equals.txt"
touch "$SC/file+plus.txt"
touch "$SC/file;semicolon.txt"
touch "$SC/.hidden-file"
touch "$SC/..double-dot-prefix"
touch "$SC/file.multiple.dots.in.name.txt"
touch "$SC/-dash-prefix.txt"
mkdir "$SC/dir with spaces"
mkdir "$SC/dir'with'quotes"

# Unicode filenames
touch "$SC/café.txt"
touch "$SC/日本語.txt"
touch "$SC/emoji🎉.txt"
touch "$SC/résumé.pdf"

# ── Deep nesting ─────────────────────────────────────────────────────────
D="$BASE/deep"
DEEP_PATH="$D"
for i in $(seq 1 20); do
    DEEP_PATH="$DEEP_PATH/level$i"
done
mkdir -p "$DEEP_PATH"
echo "deep file" > "$DEEP_PATH/deep-file.txt"

# ── File types ───────────────────────────────────────────────────────────
FT="$BASE/filetypes"
mkdir -p "$FT"

echo '{"key": "value", "array": [1, 2, 3]}' > "$FT/data.json"
echo '<root><item>text</item></root>' > "$FT/data.xml"
echo 'key: value' > "$FT/data.yaml"
echo 'key = "value"' > "$FT/data.toml"
echo 'name,age,city' > "$FT/data.csv"
echo -e 'name\tage\tcity' > "$FT/data.tsv"
echo '#!/bin/bash\necho hello' > "$FT/script.sh" && chmod +x "$FT/script.sh"
echo '#!/usr/bin/env python3\nprint("hello")' > "$FT/script.py" && chmod +x "$FT/script.py"
echo 'console.log("hello")' > "$FT/script.js"
echo '.class { color: red; }' > "$FT/style.css"
echo '<html><body>hello</body></html>' > "$FT/page.html"
echo 'plain text content here' > "$FT/readme.txt"
echo 'line 1\nline 2\nline 3' > "$FT/multiline.txt"

# Binary-ish files
dd if=/dev/urandom of="$FT/random.bin" bs=256 count=1 2>/dev/null
printf '\x89PNG\r\n\x1a\n' > "$FT/fake.png"
printf 'GIF89a' > "$FT/fake.gif"
printf '\xff\xd8\xff\xe0' > "$FT/fake.jpg"

# ── Mixed ownership ──────────────────────────────────────────────────────
OWN="$BASE/ownership"
mkdir -p "$OWN"
touch "$OWN/root-owned.txt"  # stays root-owned
touch "$OWN/user-owned.txt" && chown testuser:testuser "$OWN/user-owned.txt"

# ── Timestamps ───────────────────────────────────────────────────────────
TS="$BASE/timestamps"
mkdir -p "$TS"
touch "$TS/now.txt"
touch -t 202001010000 "$TS/old-2020.txt"
touch -t 199901010000 "$TS/old-1999.txt"
touch -t 203001010000 "$TS/future-2030.txt"

# ── Long filenames ───────────────────────────────────────────────────────
LN="$BASE/longnames"
mkdir -p "$LN"
LONG_NAME=$(python3 -c "print('a' * 200)")
touch "$LN/$LONG_NAME.txt"

# ── Multiple entries for listing tests ───────────────────────────────────
MANY="$BASE/many-files"
mkdir -p "$MANY"
for i in $(seq 1 50); do
    echo "content $i" > "$MANY/file-$(printf '%03d' $i).txt"
done

# ── Set ownership of the whole tree to testuser (except explicit exceptions)
chown -R testuser:testuser "$BASE"
# Re-apply root ownership where needed
chown root:root "$OWN/root-owned.txt"

echo "==> Test filesystem created at $BASE"
