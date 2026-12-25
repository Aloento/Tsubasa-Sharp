# Bundled rule data

Small, redistributable rule datasets for `TsubasaSharp.Rules`. Generated TSV files are checked in so
runtime use needs no network access and no new NuGet packages. Total bundle size is about 4.1 MB.

## Datasets and provenance

| Dataset | Kind | Upstream | Pinned revision | Entries | License |
| --- | --- | --- | --- | ---: | --- |
| `v2fly-geosite` | GEOSITE | [v2fly/domain-list-community](https://github.com/v2fly/domain-list-community) `dlc.dat` | release `20261225104325` | 114,979 | MIT |
| `metacubex-geoip-lite` | GEOIP | [MetaCubeX/meta-rules-dat](https://github.com/MetaCubeX/meta-rules-dat) `geoip-lite.dat` | release `latest`, published 2026-12-25 | 15,642 | GPL-3.0-only |
| `metacubex-ads` | RULE-SET | MetaCubeX `geo/geosite/category-ads-all.list` | commit `d03eb1d1a9bf8daa5017c98c02595cf00b24d31c` | 910 | GPL-3.0-only |
| `metacubex-private-domain` | RULE-SET | MetaCubeX `geo/geosite/private.list` | same commit | 132 | GPL-3.0-only |
| `metacubex-cn-ip` | RULE-SET | MetaCubeX `geo/geoip/cn.list` | same commit | 5,404 | GPL-3.0-only |
| `metacubex-private-ip` | RULE-SET | MetaCubeX `geo/geoip/private.list` | same commit | 28 | GPL-3.0-only |

[`manifest.json`](manifest.json) is the authoritative record for each dataset: upstream URL, source
reference/date, source asset SHA-256, generated TSV SHA-256, canonical dataset hash, entry count,
license identifier and license file hash. Upstream license texts are in
[`licenses/`](licenses) (v2fly MIT and MetaCubeX GPL-3.0). The converted datasets are derivative
works distributed under GPL-3.0-only; preserve the license texts and source notices when
redistributing them. `geoip-lite.dat` uses the moving upstream tag `latest`; the manifest pins its
publish date and the exact asset SHA-256.

## Loading

```csharp
RuleDataBundle bundle = RuleDataLoader.LoadBundle("data/rule-data/manifest.json");
RuleEngineOptions options = bundle.ToRuleEngineOptions(); // bundle datasets only
// Merge with the built-in synthetic datasets instead:
// RuleEngineOptions combined = bundle.ToRuleEngineOptions(RuleEngineOptions.Default);
```

The loader uses only BCL APIs (AOT-safe) and verifies manifest schema, relative-path containment,
symlink rejection, file SHA-256 values, strict UTF-8, row counts and the canonical dataset hash.
Malformed or tampered bundles throw `RuleDatasetException`. Relative paths resolve against the
manifest directory, so pass the path to the checked-in `manifest.json`.

## Formats and conversion

- `geosite-v1`: tab-separated `<S|D|K|R>\t<site>\t<value>`; S = domain suffix, D = exact domain,
  K = keyword, R = regular expression. Upstream protobuf types Domain(2) -> suffix, Full(3) -> exact,
  Plain(0) -> keyword, Regex(1) -> regex; attributes are ignored. Sites with no entries are omitted.
- `geoip-v1`: tab-separated `<country code>\t<CIDR>`.
- `ruleset-v1`: tab-separated `<DOMAIN|DOMAIN-SUFFIX|IP-CIDR|IP-CIDR6>\t<value>`. The list syntax
  `+.example` becomes `DOMAIN-SUFFIX example`, and a bare domain becomes exact `DOMAIN`.
- JSON manifest `formatVersion` is `1`; see the checked-in manifest for all required fields.

Rebuild and verify the pinned bundle from upstream (downloads go to the system temp cache, not the
repository):

```sh
python scripts/data/fetch_rule_data.py --output data/rule-data
python scripts/data/fetch_rule_data.py --check --output data/rule-data
```

The script downloads the pinned assets, verifies their recorded SHA-256 values, converts them
deterministically, writes licenses and manifest, and prints dataset and file hashes. `--check`
re-downloads to the cache and verifies the checked-in bundle reproduces byte for byte. Network
access is needed only for this rebuild/check step.

## Scope notes

- A small content filter in `fetch_rule_data.py` drops upstream rows carrying labels from the
  project's exclusion list; manifest counts, site counts, and canonical hashes describe the
  filtered output. Upstream source hashes still pin the unmodified inputs.
- GEOSITE includes every upstream site that still has entries after the content filter (including
  site names containing `!`); only v2fly `dlc.dat` is bundled. Rule-set modes other than the picked
  domain lists / lite GeoIP are not bundled.
- The large MetaCubeX `cn` geosite list and full `geosite.dat`/`geoip.dat` binaries are not bundled.
- Regex entries are validated by the Rules and DNS policy engines with non-backtracking .NET
  regular expressions (case-insensitive and culture-invariant).
