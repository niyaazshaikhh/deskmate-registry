# DeskMate Provider Registry

This repository publishes provider and model integrations as Tier 1 JSON manifests and Tier 2 signed C# adapter packs. Use the source to learn how model APIs work, test an integration, or contribute support to [DeskMate](https://github.com/niyaazshaikhh/deskmate). You can also adapt integrations for another app or platform that supports the format, subject to the applicable licensing and provider terms. Check reuse rights before redistributing source or binary artifacts.

DeskMate is a **bring-your-own-key (BYOK)** Windows app. **Model → Browse** shows the [public registry catalog](https://deskmate-registry.pages.dev/index.json). **Download** verifies and installs the provider integration. Starting a live session uses the credentials you supply to contact the provider directly.

A listing grants no account, subscription, credits, or model access. Use your own authorized credentials and follow the terms for your provider, account, region, and intended use. Provider charges can apply to practical use and live tests. Keep keys out of commits, issues, screenshots, logs, and shared configuration. [DeskMate's browse, download, and session flow](https://github.com/niyaazshaikhh/deskmate/blob/main/API.md#using-the-provider-registry) · [Provider reviews and data flow](./docs/PROVIDER_REVIEWS.md)

## Provider adapters

All adapters are BYOK. Each manifest's `termsUrl` links to the terms for that provider's API.

| Adapter | API terms |
| --- | --- |
| [Google Gemini](./adapters/google-gemini/) | [Gemini API Additional Terms](https://aistudio.google.com/docs/terms) |
| [OpenAI Compatible](./adapters/openai-compatible/) | [OpenAI Services Agreement](https://openai.com/policies/services-agreement/) |
| [OpenAI Realtime](./adapters/openai-realtime/) | [OpenAI Terms of Use](https://openai.com/policies/terms-of-use) |
| [Qwen Omni Realtime](./adapters/qwen-omni-realtime/) | [Alibaba Cloud International Terms of Use](https://www.alibabacloud.com/help/en/legal/latest/alibaba-cloud-international-website-terms-of-use-alibaba-cloud-international-website-terms-of-use) |
| [xAI Grok Voice](./adapters/xai-grok-voice/) | [xAI Terms of Service](https://x.ai/legal/terms-of-service) |

OpenAI Realtime streams voice and text replies from GPT Realtime 2.1 and GPT Realtime 2.1 Mini. It holds the latest shared-screen JPEG in memory and sends snapshots only on typed prompts or speech starts, with a 2.5-second minimum interval. DeskMate 0.1.0 exposes reasoning effort in its model picker and uses the default Marin voice and semantic voice activity detection unless model options are supplied by the host. [OpenAI Realtime conversation guide](https://developers.openai.com/api/docs/guides/realtime-conversations)

The Qwen pack defaults to Qwen 3.5 Omni Plus Realtime in Singapore. Qwen 3.8 Omni Flash Realtime requires a Model Studio workspace ID. Use an API key for the selected region and workspace. The adapter reads the per-model `region`, `voice`, and `workspaceId` options provided by the host. DeskMate 0.1.0 has no desktop controls for these options. The WebSocket API buffers screen frames alongside audio for speech turns. [Model Studio WebSocket guide](https://www.alibabacloud.com/help/en/model-studio/omni-realtime-websocket-access)

Grok Voice 3.0 streams microphone audio and typed prompts to xAI with server-side reasoning. Its default voice is Eve, and web search is off unless the host supplies the model option. DeskMate 0.1.0 still requires a capture source to start a session. The Grok Voice adapter discards those frames. [Grok Speech to Speech guide](https://docs.grok.com/developers/model-capabilities/audio/speech-to-speech)

The Google Gemini adapter is ported from DeskMate under the [Apache 2.0 license](./adapters/google-gemini/LICENSE).

## Three-Lane Trust Model

DeskMate loads external providers through three strict lanes:

1. **Lane 1 — Verified Registry Packs (`index.json`):**
   - Hosted statically (for example on Cloudflare Pages or GitHub Pages) over HTTPS.
   - Remote `.dll` adapter packs **must** carry both a valid SHA-256 digest and a valid ECDSA P-256 signature from a pinned maintainer key (`index.json` + `manifest.json`).
   - DeskMate fetches `index.json` using `ETag` / `If-None-Match` conditional requests (`304 Not Modified`) at most once every 24 hours (plus jitter) and caches it atomically in `%LocalAppData%\DeskMate\registry-cache.json`.
2. **Lane 2 — Custom Tier 1 JSON Manifests (`manifest.json`):**
   - Declarative JSON files binding an existing host protocol adapter (`protocolAdapter`).
   - Validated by `ProviderManifestValidator` (public HTTPS/WSS endpoints, loopback-only `-local` endpoints, public HTTPS `termsUrl` and optional `sourceUrl`, zero embedded secrets).
3. **Lane 3 — Opt-In Local Developer Mode (`AllowUnsignedLocalPacks`):**
   - Off by default (`false`) in DeskMate Settings (**Developer → Allow local unsigned model packs**).
   - Scoped strictly to manually staged `%LocalAppData%\DeskMate\providers\<provider-id>\` folders for local adapter iteration and source-audited builds (`Local · Unverified` badge).
   - Never relaxes signature verification for remote registry downloads.

## Repository Layout

- `manifests/<provider-id>/manifest.json` contains declarative Tier 1 manifests.
- `adapters/<provider-id>/` contains Tier 2 .NET 10 projects that build against `DeskMate.Contracts`. See [OpenAI Compatible](./adapters/openai-compatible/), [OpenAI Realtime](./adapters/openai-realtime/), [Google Gemini](./adapters/google-gemini/), [Qwen Omni Realtime](./adapters/qwen-omni-realtime/), and [xAI Grok Voice](./adapters/xai-grok-voice/).
- [Provider reviews](./docs/PROVIDER_REVIEWS.md) document the APIs, applicable terms, and unresolved implementation questions.
- `scripts/Sign-Pack.ps1` — Zero-dependency PowerShell + .NET `ECDsa` script for ECDSA P-256 key generation, `.dll` + `manifest.json` validation/signing, and deterministic `dist/index.json` emission.
- `.github/workflows/pr-validate.yml` — PR check building all adapters and validating all manifests.
- `.github/workflows/publish-registry.yml` — Main-branch pipeline that compiles adapters, signs `.dll` packs using `DESKMATE_SIGNING_PRIVATE_KEY_PEM`, attaches GitHub build provenance attestations, builds `dist/`, and deploys to Cloudflare Pages.

## Contribute an integration

For a Tier 2 adapter targeting `net10.0`, add this `PackageReference` inside an `<ItemGroup>` in the adapter project. Use version `0.1.0` of [`DeskMate.Contracts` on NuGet](https://www.nuget.org/packages/DeskMate.Contracts).

```xml
<PackageReference ExcludeAssets="runtime" Include="DeskMate.Contracts" PrivateAssets="all" Version="0.1.0"/>
```

`ExcludeAssets="runtime"` keeps `DeskMate.Contracts.dll` out of the adapter output so the plug-in uses the host’s shared assembly. `PrivateAssets="all"` prevents NuGet from passing the contracts dependency to consumers of the adapter. The [contributor guide](./docs/CONTRIBUTING_MODELS.md) covers the optional .NET CLI setup, API terms, credential handling, and local verification.

## Publish a registry instance

1. Generate a maintainer ECDSA P-256 signing keypair:
   ```powershell
   pwsh ./scripts/Sign-Pack.ps1 -NewKeyPair
   ```
2. Save the private PKCS#8 PEM as repository secret `DESKMATE_SIGNING_PRIVATE_KEY_PEM` (plus `CLOUDFLARE_API_TOKEN` and `CLOUDFLARE_ACCOUNT_ID` for Cloudflare Pages), and pin the printed public SPKI PEM inside DeskMate's `EcdsaAdapterPackVerifier`.
3. Update `Origin` in `.github/workflows/publish-registry.yml` to your custom public HTTPS domain (never `example.com`).
4. Build/validate locally before opening a PR:
   ```powershell
   pwsh ./scripts/Sign-Pack.ps1 -ValidateOnly -Origin https://deskmate-registry.pages.dev
   ```
