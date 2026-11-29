Run with the repository's .NET 10 SDK:

```powershell
dotnet run --project tests/ServiceUpdateResilience -c Release
```

This harness compiles the production manifest verifier and service updater. It
generates an ephemeral signing key, rejects altered/invalid manifests on real
background tasks, and passes those completed tasks through the updater tick.
Service, account, logging and transport dependencies use synthetic shims. It
does not contact a Nest, alter a Windows service, or read installed host State.
