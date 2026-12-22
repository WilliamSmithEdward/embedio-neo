# Upgrading to .NET 11 in EmbedIO-Neo 2.21.0

Starting with **EmbedIO-Neo 2.21.0**, the modern target framework moves from
.NET 10 (`net10.0`) to .NET 11 (`net11.0`) while retaining `.NET Standard 2.0`
(`netstandard2.0`).

The previous `net10.0` release is
[v2.20.0](https://github.com/WilliamSmithEdward/embedio-neo/tree/v2.20.0).
If you are upgrading from Neo v1 or upstream EmbedIO 3.x, also review the
[v1-to-v2 migration guide](neo-v1-to-v2.md) and the
[EmbedIO 3.x upgrade checklist](upgrading-from-embedio-3.md).

## Modern target framework moves from .NET 10 to .NET 11

EmbedIO-Neo 2.21.0 replaces its `net10.0` target framework with `net11.0` across
all shipped libraries and the command-line server:

| Package | 2.20.0 targets | 2.21.0 targets |
| --- | --- | --- |
| `EmbedIO-Neo` | `netstandard2.0;net10.0` | `netstandard2.0;net11.0` |
| `EmbedIO-Neo.DependencyInjection` | `netstandard2.0;net10.0` | `netstandard2.0;net11.0` |
| `EmbedIO-Neo.JsonServer` | `netstandard2.0;net10.0` | `netstandard2.0;net11.0` |
| `EmbedIO-Neo.Jwt` | `netstandard2.0;net10.0` | `netstandard2.0;net11.0` |
| `EmbedIO-Neo.Testing` | `netstandard2.0;net10.0` | `netstandard2.0;net11.0` |
| `EmbedIO-Neo.Cli` | `net10.0` | `net11.0` |
| `EmbedIO-Neo.Quic.Native` | native runtime assets (`net10.0` dependency) | native runtime assets (`net11.0` dependency) |

### Rationale

.NET 11 GA shipped with runtime 11.0.1 and SDK 11.0.101. Moving the modern
target framework to `net11.0` in 2.21.0 keeps EmbedIO-Neo aligned with current
.NET security servicing, base-class-library updates, .NET 11 analyzers, and MAUI
11 platform workloads without multiplying package target matrices.

### Affected consumers

- **Applications targeting `net10.0`**: NuGet will no longer select the modern
  asset on `net10.0` in 2.21.0+. Instead, package restore falls back to the
  retained `netstandard2.0` asset, which lacks HTTP/3, HTTP/2 over TLS (ALPN),
  Brotli compression, `WithTelemetry()`, SNI TLS certificate selection, and
  Native AOT annotations. Upgrade your application's `<TargetFramework>` to
  `net11.0` to retain full modern functionality, or stay on `EmbedIO-Neo`
  `2.20.0` until you are ready to adopt .NET 11.
- **Users of `EmbedIO-Neo.Cli`**: The global/local tool requires the .NET 11
  runtime starting in 2.21.0.
- **Applications targeting .NET Framework or `.NET Standard 2.0`**: The
  `netstandard2.0` asset is retained. Runtime dependency groups stay aligned on
  `11.0.1` (`System.Threading.RateLimiting`, `System.Text.Json`,
  `Microsoft.Bcl.Cryptography`, and the Microsoft DI/Hosting abstractions in
  `EmbedIO-Neo.DependencyInjection`).

### Unchanged contracts and platform floors

- No public APIs, namespaces, package IDs, assembly names, or runtime defaults
  were removed or changed by this target-framework update.
- Native `EmbedIO-Neo.Quic.Native` Linux and macOS baseline floors remain
  unchanged: glibc 2.27 (Ubuntu 18.04), musl 1.2.3 (Alpine 3.17), and macOS
  14.0, matching .NET 11's documented OS baselines.

## Upgrade steps

1. Install the .NET 11 SDK (`11.0.101` or later; repository source builds pin
   the exact SDK version in `global.json`).
2. Update your application's `<TargetFramework>` (or `<TargetFrameworks>`) from
   `net10.0` (including platform TFMs such as `net10.0-android`, `net10.0-ios`,
   `net10.0-maccatalyst`, and `net10.0-windows10.0.19041.0`) to `net11.0`.
3. If your application uses .NET MAUI, update `Microsoft.Maui.Controls` to
   `11.0.20` (or later) and install the matching .NET 11 MAUI workloads (Xcode
   27.2 for iOS and Mac Catalyst; Android requires `SupportedOSPlatformVersion`
   `24.0` or later). Note that on .NET 11.0.1, iOS Simulator and Mac Catalyst
   Debug builds running under the CoreCLR interpreter hit
   [dotnet/runtime#137632](https://github.com/dotnet/runtime/issues/137632) in
   unoptimized (`Optimize=false`) generic `async` state machines with `when`
   exception filters. Published NuGet packages compile `EmbedIO` in `Release`
   (`Optimize=true`) and are unaffected; source-referenced MAUI Debug projects
   should build `EmbedIO.csproj` in `Release` until
   [dotnet/runtime#138007](https://github.com/dotnet/runtime/pull/138007) ships.
4. Restore, rebuild, and re-run your application's HTTP, HTTPS, HTTP/3,
   WebSocket, serialization, and platform tests against the upgraded target.
