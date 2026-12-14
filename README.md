# Arcanum

## Install

Use a normal user account. Download packages and `SHA256SUMS.txt` from [GitHub Releases](https://github.com/Retro-Downfall/RetroDownfall.Arcanum/releases).

### macOS (Apple Silicon)

```bash
(
  installer=$(mktemp)
  trap 'rm -f "$installer"' EXIT
  curl -fsSL https://raw.githubusercontent.com/Retro-Downfall/RetroDownfall.Arcanum/main/install.sh -o "$installer" &&
    bash "$installer"
)
```

The installer verifies the stable release checksum, signature, and notarization. Run it again to upgrade. Add `$HOME/.local/bin` to your `PATH` if needed, then run `arcanum setup`. For manual installation, verify and extract `arcanum-osx-arm64.zip` and keep the executable with its bundled libraries.

### Windows (x64 or ARM64)

Install the **Microsoft Visual C++ Redistributable** for your architecture. [x64](https://aka.ms/vs/17/release/vc_redist.x64.exe) · [ARM64](https://aka.ms/vs/17/release/vc_redist.arm64.exe)

Verify the release ZIP against `SHA256SUMS.txt` and extract it. The Windows binaries are unsigned, so SmartScreen may prompt. In PowerShell, open the extracted folder and run:

```powershell
.\arcanum.exe setup
.\arcanum.exe
```

On macOS, run `arcanum` after setup to open Command Center. Choose your model endpoint in setup, then start a Session. Use `arcanum run "Hello"` for a single prompt or `arcanum serve` to run the HTTP host.

## About Arcanum

Arcanum is a local-first AI assistant for your terminal. Use the interactive Command Center, CLI, or OpenAI-compatible Chat Completions API with Ollama, another local model server, or a hosted provider.

- **Work through coding tasks.** Give the agent tools to search and edit project files, run checks, and use MCP servers. Send a correction during an active turn or stop it from Command Center.
- **Find and reuse context.** Find exact terms or use optional semantic search to find related passages. The encrypted local Grimoire stores Sessions and attachments. Opt-in memory records where recalled information came from.
- **Organize projects and repeat workflows.** Group Sessions in Campaigns, save repeatable workflows as Spells, and coordinate local and remote agents with the opt-in Guild.
- **Back up and restore your work.** Verify encrypted backups of Sessions, memories, attachments, and settings before restoring them on this computer or moving to another.

[Learn more at retrodownfall.com](https://retrodownfall.com/).

## Documentation

- [Quick orientation](docs/Arcanum.Design.Human.md)
- [Commands and troubleshooting](docs/Arcanum.Command.Reference.md)
- [Configuration](docs/Compendium.README.md)
- [HTTP API](docs/Arcanum.API.md)
- [Architecture](docs/Arcanum.DESIGN.md)
- [Build from source and contribute](docs/Arcanum.Engineering.md)

## License

[MIT](LICENSE)

Copyright (c) 2026 Retro Downfall

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files (the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
