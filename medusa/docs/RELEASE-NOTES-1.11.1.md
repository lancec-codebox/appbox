# Medusa 1.11.1

Library storage loads its R2 keys from the Nexis drive.

- Reads `medusa/config/library.json` (`v` 1, https `r2Endpoint`, `r2AccessKeyId`, `r2SecretAccessKey`) with the Nexis key Medusa already holds, and saves it like typed keys (uploads turn on).
- Automatic: once, in the background at app start, only when no R2 keys are set and a Nexis key exists.
- Settings > Library storage > **Load from Nexis**: always reads, replaces keys already set, and says "Loaded: endpoint and keys" or why not ("No library settings in Nexis", "The settings file in Nexis is empty or not valid", a bad endpoint or a missing key). A failed load changes nothing. Messages name fields, never values.
- Manual fields and the setup import are unchanged.
- `NexisApi.getBytes(blob)`: GET, null on 404.
