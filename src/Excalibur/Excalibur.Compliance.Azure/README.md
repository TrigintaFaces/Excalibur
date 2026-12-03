# Excalibur.Compliance.Azure

Azure Key Vault integration for the Dispatch compliance framework. Provides IKeyManagementProvider implementation with HSM support, key rotation, caching, and multi-region DR capabilities.

## Installation

```bash
dotnet add package Excalibur.Compliance.Azure
```

## Quick Start

```csharp
services.AddAzureKeyVaultKeyManagement(azure => azure
    .VaultUri(new Uri("https://my-vault.vault.azure.net/")));
```

### Key wrapping trust boundary

A wrapped data key records the versioned key URI that wrapped it. An unwrap uses that URI only when it
names a version of the requested key in the configured `VaultUri`; any other URI is refused with
`EncryptionErrorCode.AccessDenied`, so a stored row cannot aim an unwrap at another vault or key. The
provider uses one credential for its lifetime and reuses one cryptography client per key version.

## Documentation

See the [main documentation](https://github.com/TrigintaFaces/Excalibur) for detailed guides and API reference.

## License

This package is part of the Excalibur framework. See [LICENSE](https://github.com/TrigintaFaces/Excalibur/blob/main/LICENSE) for license details.
