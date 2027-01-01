# The box a promo video's stack runs in: hostname `devbox`, user `demo`, HOME /home/demo.
#
# Nothing is built in here. `start-demo-stack.mjs --prepare` builds on the recording host and the
# checkout is mounted read-mostly at /opt/beagleterm; this image only supplies what the RUNNING app
# and its terminals need. The point is what a recording shows: the backend and daemon read the
# machine name and user name from the OS (Environment.MachineName / UserName), the terminals' prompts
# print them, and htop lists every process it can see. In a container all of that is the demo's.
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble

# node runs Vite and the mock agents.
COPY --from=node:24-bookworm /usr/local/bin/node /usr/local/bin/node
# npm: the films start their build as anyone would, with `npm run build`.
COPY --from=node:24-bookworm /usr/local/lib/node_modules/npm /usr/local/lib/node_modules/npm
RUN ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm

RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
      git openssh-client htop vim less man-db python3 python3-pil python3-pytest gnuplot-nox fonts-dejavu-core tmux procps psmisc ca-certificates bash-completion \
 && rm -rf /var/lib/apt/lists/*

# The base image has PowerShell as a .NET tool, which keeps its modules (Compress-Archive's too) in a folder of its own.
# BeagleTerm looks where the PowerShell package puts them, as on a computer it is installed on.
RUN set -e; \
    modules="$(find /usr/share/powershell -type d -name Microsoft.PowerShell.Archive | head -1)"; test -n "$modules"; \
    mkdir -p /opt/microsoft/powershell/7; ln -s "$(dirname "$modules")" /opt/microsoft/powershell/7/Modules

# The demo user owns what it writes to the mounted checkout under the host's own uid.
ARG UID=1000
ARG GID=1000
RUN set -e; \
    if getent passwd "$UID" >/dev/null; then userdel -r "$(getent passwd "$UID" | cut -d: -f1)"; fi; \
    if ! getent group "$GID" >/dev/null; then groupadd -g "$GID" demo; fi; \
    useradd -m -u "$UID" -g "$GID" -s /bin/bash demo
USER demo
WORKDIR /home/demo
ENV USER=demo LOGNAME=demo SHELL=/bin/bash LANG=C.UTF-8 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
