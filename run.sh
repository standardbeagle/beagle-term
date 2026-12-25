unset BEAGLE_PRECOMPILE_PAYLOAD  # builds no app (scripts/build.sh); the deploy would install an old one
./scripts/build.sh && ./scripts/deploy.sh && powershell.exe -Command beagle-term
