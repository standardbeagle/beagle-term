#!/bin/bash
unset PSHOME
export PSHOME=/usr/lib/microsoft/powershell/7
cd /mnt/c/Users/dev/work/beagle-term
exec dotnet run --project src/BeagleTerm/BeagleTerm.csproj -p:SkipFrontend=true -- --dev-server --port 5280
