# Stops the ticker, then compares every byte received with the remote ring, and looks for stalls in its own clock.
param($r) $null=$r.TrySend('t',++$r.Seq,'Q',8000); for($i=0;$i -lt 200 -and -not $r.End;$i++){Start-Sleep -m 100}; $r.Log.Flush()
$remote=[IO.MemoryStream]::new(); $o=0L; while($true){ $x="$($r.RunRs("param(`$o) [BtTerm]::Get('t').Read(`$o,262144,100)",$o))"; if($x -notmatch '^\d'){break}; $b=[Convert]::FromBase64String($x.Split(' ')[1]); $remote.Write($b); $o+=$b.Length }
$got=[byte[]]::new($r.Log.Length); $f=[IO.File]::Open($r.Log.Name,'Open','Read','ReadWrite'); $f.ReadExactly($got); $f.Dispose()
$same=[Linq.Enumerable]::SequenceEqual([byte[]]$got,[byte[]]$remote.ToArray()); $text=[Text.Encoding]::UTF8.GetString($got)
$ms=[regex]::Matches($text,'tick (\d{6})(?: |\x1b\[\d*C)+(\d+)'); $gap=0; for($i=1;$i -lt $ms.Count;$i++){ $gap=[Math]::Max($gap,[long]$ms[$i].Groups[2].Value-[long]$ms[$i-1].Groups[2].Value) }
"VERIFY identical=$same bytes=$($got.Length)/$($remote.Length) ticks=$($ms.Count) longest pause in the program=${gap}ms keys=$(([regex]::Matches($text,'KEY<(.)>')|%{$_.Groups[1].Value}) -join '') end=$($r.End) gaps=$($r.Gaps) holes=$($r.Holes) repumps=$($r.Repumps)"
