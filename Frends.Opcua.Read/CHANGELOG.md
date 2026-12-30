# Changelog

## [2.0.0] - 2026-12-29

### Added

- Added .NET 10 as a target framework alongside net8.0.
- **[Breaking Change]** Updated OPC Foundation OPC UA Client to 2.0.2. Task inputs and results are unchanged, but internal implementation has been updated to use the new OPC UA Client API. This may affect compatibility with certain OPC UA servers.
- Due to OPC UA Client update, application certificate is now stored under `<PkiRootPath>/own` instead of being created in memory.

## [1.1.0] - 2026-07-23

### Fixed

- Updated copyright information to comply with Frends platform standards.

## [1.0.0] - 2026-05-18

### Added

- Initial implementation
