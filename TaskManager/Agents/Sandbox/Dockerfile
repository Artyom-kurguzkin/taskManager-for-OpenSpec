# Template for sbx: Docker's Claude sandbox image plus PowerShell 7, .NET SDK 10 and node LTS.
# Copied from agent-sandbox (commit 246008e) for Repo Tasks' chat panel (#wi247), plus the pinned ACP adapter.
# Built by the app (SandboxLauncher: docker build, docker save, sbx template load) when this file or managed-settings.json changes; never run by hand.
ARG SBX_CLAUDE=docker.io/sbx/claude:2.1.331
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet
FROM node:lts-slim AS node

FROM ${SBX_CLAUDE}
USER root

# PowerShell 7 from Microsoft's apt repo (Debian 13) and the libraries the .NET SDK needs
RUN touch /etc/shells \
 && apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl libicu76 libssl3t64 zlib1g libstdc++6 libatomic1 \
 && curl -fsSL https://packages.microsoft.com/config/debian/13/packages-microsoft-prod.deb -o /tmp/ms.deb \
 && dpkg -i /tmp/ms.deb && rm /tmp/ms.deb \
 && apt-get update && apt-get install -y --no-install-recommends powershell \
 && rm -rf /var/lib/apt/lists/*

COPY --from=dotnet /usr/share/dotnet /usr/share/dotnet
COPY --from=node /usr/local/bin/node /usr/local/bin/node
COPY --from=node /usr/local/lib/node_modules /usr/local/lib/node_modules
RUN ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet \
 && ln -s ../lib/node_modules/npm/bin/npm-cli.js /usr/local/bin/npm \
 && ln -s ../lib/node_modules/npm/bin/npx-cli.js /usr/local/bin/npx
ENV DOTNET_ROOT=/usr/share/dotnet DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 POWERSHELL_TELEMETRY_OPTOUT=1

# The ACP adapter the app runs with sbx exec -i; it drives the image's own claude, not the one bundled in the package.
RUN npm i -g @agentclientprotocol/claude-agent-acp@0.113.0
ENV CLAUDE_CODE_EXECUTABLE=/home/agent/.local/bin/claude

# Root-owned Claude Code policy: no prompts for shell/edits, git push denied, WebFetch asks, WebSearch allowed.
COPY managed-settings.json /etc/claude-code/managed-settings.json
RUN chmod 0644 /etc/claude-code/managed-settings.json \
 && rm -f /etc/sudoers.d/agent && gpasswd -d agent sudo && gpasswd -d agent docker

USER agent
