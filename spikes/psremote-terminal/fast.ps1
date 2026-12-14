$b=[IO.File]::ReadAllBytes('C:\s\big.txt'); $o=[Console]::OpenStandardOutput(); for($i=0;$i -lt $b.Length;$i+=65536){ $o.Write($b,$i,[Math]::Min(65536,$b.Length-$i)) }
