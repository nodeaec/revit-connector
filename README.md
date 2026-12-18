# Node.aec Connector for Autodesk Revit

## Integrate with a coding agent

Point your coding agent (Claude Code, Codex, OpenCode, Cursor, Antigravity, etc.) at this repository: it integrates Node.aec licensing into an existing Revit plugin or scaffolds a new licensed plugin.

Replace `<your-product-slug>` with the product slug registered on Node.aec.

**Existing plugin:**

```text
Integrate Node.aec licensing into my existing Autodesk Revit plugin (product slug: <your-product-slug>).
Follow the agent instructions in the repository https://github.com/nodeaec/revit-connector (start at AGENTS.md).
Before changing any files, ask me the questions required there and wait for my answers.
When finished, build the plugin and list the manual Revit checks I still have to run.
```

**New plugin:**

```text
Create a new Autodesk Revit plugin licensed through Node.aec (product slug: <your-product-slug>).
Follow the agent instructions in the repository https://github.com/nodeaec/revit-connector (start at AGENTS.md).
Before writing any code, ask me the questions required there and wait for my answers.
When finished, build the plugin and list the manual Revit checks I still have to run.
```

The agent instructions live in [`AGENTS.md`](AGENTS.md) and [`.agents/skills/licensing-integrate/SKILL.md`](.agents/skills/licensing-integrate/SKILL.md); the manual path ([Partner Integration Guide](docs/PARTNER_INTEGRATION.md) and [Plugin integration in 30 seconds](#plugin-integration-in-30-seconds)) continues below.

**Next step after integration:** the product slug passed to `Gate.Validate("<your-product-slug>")` must match the exact lowercase kebab-case slug registered on Node.aec; a typo blocks every user with `GateReason.ProductNotFound`. To publish your plugin and each release, follow the [Node.aec Developer API](https://docs.nodeaec.com.br/) and the [Publishing versions and releases guide](https://docs.nodeaec.com.br/versions-and-releases). Because `NodeAec.Licensing.Lite` is 100% offline, `network.hasAccess: true` is **not** required in your [Security Manifest](https://docs.nodeaec.com.br/submissions-and-manifests) solely for licensing.

---

The Node.aec Connector is a Revit add-in (Revit 2023–2027) that handles the licenses of every
plugin sold through [Node.aec](https://nodeaec.com.br).

- **End users** sign in once in the browser, and all their Node.aec plugins are unlocked on
  that computer, including up to 30 days offline.
- **Plugin developers** add one line to their commands to check the license. They don't need
  a server, login screens or license keys of their own.

Everything appears on a single **Node.aec** tab in the Revit Ribbon.

---

## Where to start

| I want to… | Read |
|---|---|
| Install and use the Connector | [User Manual](docs/USER_MANUAL.md) |
| Protect **my existing plugin** with Node.aec licensing | [Partner Integration Guide](docs/PARTNER_INTEGRATION.md) |
| Start a **new plugin** with licensing built in | [Template](https://github.com/nodeaec/templates-revit#readme) (`dotnet new nodeaec-revit-plugin`) |
| Learn from a **working example** | [Sample Plugin](https://github.com/nodeaec/revit-sample-plugin#readme) |
| Have a **coding agent** do any of these | [Integrate with a coding agent](#integrate-with-a-coding-agent) and [`.agents/skills/licensing-integrate/SKILL.md`](.agents/skills/licensing-integrate/SKILL.md) |
| **Publish** your plugin and versions on Node.aec | [Node.aec Developer API](https://docs.nodeaec.com.br/) and [Publishing versions and releases](https://docs.nodeaec.com.br/versions-and-releases) |
| Understand how it works inside (security, flow) | [Architecture](docs/ARCHITECTURE.md) |
| See the server API contract | [Licensing API](docs/licensing-api.md) |
| Change this repository | [Building](#building) below and [AGENTS.md](AGENTS.md) |

---

## Plugin integration in 30 seconds

Add the [`NodeAec.Licensing.Lite`](https://www.nuget.org/packages/NodeAec.Licensing.Lite)
package (`dotnet add package NodeAec.Licensing.Lite`), then at the start of each paid command:

```csharp
using NodeAec.Licensing;

var gate = Gate.Validate("meu-plugin");
if (!gate.IsLicensed)
{
    // The message already explains why and what to do, in Portuguese or English.
    TaskDialog.Show("Node.aec", gate.GetMessage(MessageLanguage.English));
    return Result.Cancelled;
}
```

Replace `"meu-plugin"` with the product slug registered on Node.aec. The check runs locally and
never touches the network, so `network.hasAccess: true` is **not** required in your Security
Manifest solely for licensing. Your plugin can be installed as a `.addin` or as a `.bundle`.
The full guide covers the Ribbon tab, packaging and a nicer dialog; the
[Sample Plugin](https://github.com/nodeaec/revit-sample-plugin) is a complete working example.

---

## Building

Requirements: Windows 10/11, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0),
PowerShell, and the Revit year(s) you build for.

```powershell
dotnet build NodeAec.Connector.sln -c Release   # default: Revit 2026
dotnet test  NodeAec.Connector.sln -c Release   # headless, no Revit needed

# Package the bundle (.zip + Setup.exe for Revit 2023-2027) and install it locally
powershell -ExecutionPolicy Bypass -File scripts\release.ps1 -Version 0.5.0 -Install
```

One run builds all three Revit groups (`2023-2024`, `2025-2026`, `2027`) into one bundle. Details are
in [Architecture → Build matrix](docs/ARCHITECTURE.md#build-matrix-and-packaging).

---

## Contributing

See our [Contributing Guide](CONTRIBUTING.md) for full details on branch strategy, semantic commits, and engineering standards.

1. Branch from `main` (`feat/<slug>` or `fix/<slug>`).
2. Follow [AGENTS.md](AGENTS.md) and [CONTRIBUTING.md](CONTRIBUTING.md).
3. Build with 0 errors and keep all tests green.
4. Open a Pull Request explaining what changed and why.

## Links

[Portal](https://nodeaec.com.br) · [Catalog](https://nodeaec.com.br/products) ·
[Developer area](https://nodeaec.com.br/workspace) ·
[Issues](https://github.com/nodeaec/revit-connector/issues)
