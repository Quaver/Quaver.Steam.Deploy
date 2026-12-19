# Quaver.Steam.Deploy [![Discord](https://discordapp.com/api/guilds/354206121386573824/widget.png?style=shield)](https://discord.gg/quaver)
🔨 Tool used to deploy Quaver for both offline and Steam builds.

Developed for internal purposes. No support or documentation for this software is provided.

## macOS Steam depots

The macOS self-contained publishes are packaged separately; they must not be merged with `lipo`.

- Depot `980612` contains `content-osx-arm64` and must be restricted to macOS ARM64 in Steamworks.
- Depot `980614` contains `content-osx-x64` and must be restricted to macOS x86_64 in Steamworks.

Steam deployments ask whether to upload a new Intel build and default to no. A deployment that skips depot
`980614` does not support Intel users on that canary build; it does not replace the Intel build already live on
the stable/default branch.

# License

All of the code in this repository is licensed under the Apache 2.0 License. 

View the [LICENSE](https://github.com/Swan/Quaver.Cron/blob/master/LICENSE) file for more information.

