#!/usr/bin/env bash
# check-private-names.sh
#
# Fails when a tracked text file names private infrastructure: a machine, a tailnet address, a
# personal mailbox, a client project. The names live in tools/lint/private-names.txt, hashed, so the
# list does not publish what it guards; see the header of that file for the format and for what
# counts as a match. tools/lint/check-private-names.ps1 is the same check for the Windows dev loop.
#
# Exit code:
#   0 = clean
#   1 = a private name was found
#   2 = usage / environment error
#
# Usage:
#   bash tools/lint/check-private-names.sh                # scan every tracked text file
#   bash tools/lint/check-private-names.sh FILE...        # scan only these files
#   bash tools/lint/check-private-names.sh --hash NAME    # print the line that adds NAME to the list
#
# Dependencies: git, perl (core modules only; both ship with Git for Windows too).

set -u

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
LIST="${PRIVATE_NAMES_FILE:-$SCRIPT_DIR/private-names.txt}"

command -v perl >/dev/null || { echo "check-private-names: perl is required" >&2; exit 2; }

if [ "${1:-}" = "--hash" ]; then
    [ $# -eq 2 ] || { echo "usage: $0 --hash NAME" >&2; exit 2; }
    printf '%s' "$2" | perl -MDigest::SHA=sha256_hex -ne 'print "sha256:", sha256_hex(lc $_), "  # <what it is>\n"'
    exit 0
fi

[ -f "$LIST" ] || { echo "check-private-names: no list at $LIST" >&2; exit 2; }
cd "$REPO_ROOT" || exit 2

if [ $# -gt 0 ]; then
    printf '%s\0' "$@"
else
    git ls-files -z
fi | perl -MDigest::SHA=sha256_hex -e '
    use strict; use warnings;
    my $list = shift @ARGV;
    my (%hashes, @regexes);
    open my $lf, "<", $list or die "cannot read $list: $!\n";
    while (<$lf>) {
        s/\r?\n\z//; s/\s+#.*\z//; s/^\s+//; s/\s+\z//;
        next if $_ eq "" || /^#/;
        if (/^sha256:([0-9a-fA-F]{64})$/) { $hashes{lc $1} = 1 }
        elsif (/^regex:(.+)$/)            { push @regexes, qr/$1/ }
        else { die "$list: cannot read line $.: $_\n" }
    }
    close $lf;

    # The pieces of one word that are checked against the hashes (see private-names.txt).
    sub pieces {
        my ($word) = @_;
        my %out;
        my @segs = grep { length } split m{[/\\]+}, $word;
        for my $i (0 .. $#segs) {
            $out{"$segs[$i-1]/$segs[$i]"} = 1 if $i > 0;
            for my $part ($segs[$i], split /\@/, $segs[$i]) {
                for my $piece ($part, (split /\./, $part)[0] // "") {
                    my $p = $piece;
                    $p =~ s/^[._:-]+//; $p =~ s/[._:-]+\z//;
                    next unless length $p;
                    $out{$p} = 1;
                    my @h = split /-/, $p;
                    next if @h < 2 || @h > 8;
                    for my $a (0 .. $#h) { for my $b ($a .. $#h) { $out{join "-", @h[$a .. $b]} = 1 } }
                }
            }
        }
        return keys %out;
    }

    my @files = do { local $/ = "\0"; map { chomp; $_ } <STDIN> };
    my (%seen, $found);  # %seen: word -> the pieces of it that are private
    for my $file (@files) {
        next unless -f $file && -T _;
        open my $fh, "<", $file or next;
        while (my $line = <$fh>) {
            for my $re (@regexes) {
                while ($line =~ /$re/g) { print "$file:$.: $&\n"; $found = 1 }
            }
            next unless %hashes;
            while ($line =~ m{([A-Za-z0-9][A-Za-z0-9._\@/\\-]*)}g) {
                my $hits = $seen{$1} //= [grep { $hashes{sha256_hex(lc $_)} } pieces($1)];
                for my $p (@$hits) { print "$file:$.: $p\n"; $found = 1 }
            }
        }
        close $fh;
    }
    if ($found) {
        print STDERR "\ncheck-private-names: private names found (list: tools/lint/private-names.txt).\n",
                     "Use the public aliases: basehub, basebox, buildhostN, 100.64.0.x, /home/dev.\n";
        exit 1;
    }
    print "check-private-names: clean\n";
' "$LIST"
