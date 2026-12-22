---
category: Maintenance
---

- **Maintenance:** CI Linux test shards no longer run a per-run calibration build or wait for sibling legs; every leg derives its shard from the commit and the committed duration profile and logs the partition hash, so one late or failed leg cannot fail the others. Closes `ci-linux-calibration-sibling-wait-coupling`.
