# The SSH host of the films: the E2E fixture (sshd, .NET, PowerShell) as somebody's own server. User `demo`,
# the distribution's old Node, its mosh-server, and the shop project the films work on.
FROM bt-demo-ssh-host:keyauth
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends nodejs npm mosh locales less procps \
 && locale-gen en_US.UTF-8 && rm -rf /var/lib/apt/lists/*
RUN useradd -m -s /bin/bash demo && cp -r /home/testuser/.ssh /home/demo/.ssh && chown -R demo:demo /home/demo/.ssh
COPY --chown=demo:demo shop /home/demo/shop
USER demo
WORKDIR /home/demo
RUN printf '\nPS1="demo@\\h:\\w\\$ "\nunset HISTFILE\nalias logs="tail -n 3 ~/shop/server.log"\n' >> .bashrc \
 && sed -i '1i export LANG=en_US.UTF-8' .bashrc \
 && printf '[user]\n\tname = Demo\n\temail = demo@example.com\n[init]\n\tdefaultBranch = main\n' > .gitconfig \
 && cd shop && sh scripts/history.sh
USER root
