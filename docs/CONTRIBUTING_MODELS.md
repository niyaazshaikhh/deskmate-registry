# Contributing Models to DeskMate

Contribute a provider integration to [DeskMate](https://github.com/niyaazshaikhh/deskmate), the BYOK host, or study the same format for a compatible host. Choose a declarative Tier 1 manifest when a reviewed adapter already implements the wire protocol. Use Tier 2 when your integration needs its own adapter.

## What to include in a provider submission

Add or update the provider's entry in [Provider reviews](./PROVIDER_REVIEWS.md). Include:

- The provider, exact API and model IDs, protocol version, endpoint, and supported inputs, outputs, and settings.
- Official API documentation, applicable terms and use policies, pricing and data-use sources, and the date reviewed. Explain account, test or trial, production, region, age, and audience restrictions that matter to the integration.
- How users obtain authorized credentials, where the host stores them, how the adapter authenticates, and which services receive credentials and each kind of request data. Describe startup checks, proxies or other intermediaries, diagnostics, local persistence, and provider handling separately.
- Known limitations, the checks you performed, and unresolved questions about distribution or implementation. Explain what behavior needs review and link to the relevant provider source. A disclosure or successful test does not resolve an implementation mismatch.

A catalog listing grants no model access. Use synthetic inputs and test doubles for repeatable checks. For a live test, use an authorized account and check its terms, quotas, and charges. Keep real keys out of commits, issues, screenshots, logs, and shared configuration.

---

## Lane 1 & Lane 2 — Submit a Tier 1 Declarative JSON Manifest (Recommended)

Use this lane when your provider speaks an existing DeskMate host protocol (`protocolAdapter`).

1. Create `manifests/<provider-id>/manifest.json` using the [DeskMate manifest schema](https://github.com/niyaazshaikhh/deskmate/blob/main/MODEL_IMPLEMENTATION_GUIDE.md).
2. Choose a lowercase provider slug `id` (`[a-z0-9-]`, max 64 chars, no Windows reserved device names like `con`, `nul`, `com1`).
3. Ensure:
   - `endpoint` is public `https://` or `wss://` (or loopback-only for `-local` adapters).
   - `termsUrl` is a public `https://` link without credentials (`user:pass@`).
   - `sourceUrl` (recommended) is a public `https://` URL to your provider integration or documentation repo.
   - Zero real API keys, tokens, or secret-like option keys appear anywhere in `manifest.json`.
   - `manifestVersion` and `minAppVersion` use `MAJOR.MINOR.PATCH` SemVer.
4. Open a pull request. `pr-validate.yml` verifies schema rules automatically. Once merged, `publish-registry.yml` hashes your manifest and publishes `dist/index.json`.

---

## Lane 1 — Submit a Tier 2 Open-Source C# Adapter Pack (`DeskMate.Contracts`)

Use this lane when your provider requires custom streaming, framing, or wire formatting.

1. Create `adapters/<provider-id>/` with a standalone `net10.0` class library and `manifest.template.json`. See the [OpenAI Compatible integration](../adapters/openai-compatible/) for the layout.
2. Add this `PackageReference` inside an `<ItemGroup>` in the adapter project. Use version `0.1.0` of [`DeskMate.Contracts` on NuGet](https://www.nuget.org/packages/DeskMate.Contracts).

   ```xml
   <PackageReference ExcludeAssets="runtime" Include="DeskMate.Contracts" PrivateAssets="all" Version="0.1.0"/>
   ```

   `ExcludeAssets="runtime"` keeps `DeskMate.Contracts.dll` out of the adapter output so the plug-in uses the host’s shared assembly. `PrivateAssets="all"` prevents NuGet from passing the contracts dependency to consumers of the adapter. Keep host assemblies out of the pack and compile only against the published contracts.

   On a new adapter project, you can use `dotnet package add DeskMate.Contracts --version 0.1.0 --no-restore` to create the reference. Add `ExcludeAssets` and `PrivateAssets` as shown before restoring or building.
3. Implement a `public sealed class` inheriting `IModelProtocolAdapter` with a public parameterless constructor:
   - Never log credentials, transcripts, audio buffers, or screen frames.
   - Disable automatic HTTP redirects (`AllowAutoRedirect = false`) and verify target hosts/addresses against `ProviderEndpointPolicy`.
   - Honor `CancellationToken` cleanly and dispose sockets/streams deterministically in `DisposeAsync()`.
4. Keep `manifest.template.json` complete (the publish workflow automatically compiles `Release`, injects `adapterPack.sha256` and `adapterPack.signature` using the maintainer ECDSA P-256 key, and publishes `dist/index.json`).

---

## Lane 3 — Local Developer Mode Testing

Before submitting a PR (or while iterating on a private adapter):

1. Build your adapter in Release:
   ```powershell
   dotnet build ./adapters/<provider-id>/<YourAdapter>.csproj -c Release
   ```
2. Copy `<YourAdapter>.dll` and `manifest.json` (with exact lowercase `adapterPack.sha256`, omitting `signature`) into:
   ```text
   %LocalAppData%\DeskMate\providers\<provider-id>\
   ```
3. In DeskMate, open **Settings → Developer** and enable **Allow local unsigned model packs**.
4. Verify your provider loads in **Model > Installed** with the `Local · Unverified` badge, then disable **Developer** mode before regular daily use.
