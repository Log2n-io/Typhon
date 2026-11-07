# 10. A5: the S3 upload path (draft for INFRA)

**Status:** draft (2026-11-07). Nothing is uploaded and no AWS resource exists; the GitHub Release upload itself
still waits for Loïc's go. Decisions it builds on: D10 and the delivery table in `0MAIN/README.md` §7.1 (private S3 +
CloudFront with OAC, same domain as the client, immutable `<id>-<rev>` names, compression inside the files).

## 1. Split of responsibilities

| | ASSET (this module) | INFRA |
|---|---|---|
| Input | the published folder (`build/assets`) or a fetched Release zip, verified against its lock | — |
| Output | **`asset.py s3-plan`**: a JSON upload plan, credential-free, deterministic | consumes the plan |
| AWS | never touches AWS, holds no credentials | owns the bucket, the distribution, the OIDC role, the upload job |

ASSET stays runnable on any machine without AWS (D10: "no AWS needed to develop"). INFRA's job is a thin executor
over the plan. It can be the AWS CLI in a workflow (`aws s3api put-object` per entry) or a small boto3 script.

## 2. The plan (`s3-plan --catalogue N [--known keys.txt]`)

```json
{
  "schema": 1, "catalogue_version": 45, "prefix": "assets/",
  "objects": [
    {"key": "assets/kk.adv.knight-12.glb", "file": "kk.adv.knight-12.glb", "bytes": 81234,
     "sha256": "<hex>", "content_type": "model/gltf-binary",
     "cache_control": "public, max-age=31536000, immutable"}
  ],
  "catalogue": {"key": "assets/catalogue-45.json", "cache_control": "public, max-age=31536000, immutable"},
  "pointer": {"key": "assets/catalogue.json", "cache_control": "public, max-age=60", "body": {"schema": 1, "version": 45, "catalogue": "catalogue-45.json"}}
}
```

- **Objects** = exactly the files catalogue N names (its `sha256` table, as `release` zips them), minus the keys INFRA
  says the bucket already holds (`--known`: a listing; published names are immutable, so a present key never needs a
  re-upload). Sorted by key, so the plan is byte-stable.
- **Content types:** `.glb` `model/gltf-binary` · `.ktx2` `image/ktx2` · `.json` `application/json` · `.png`
  `image/png` · `.js` `text/javascript` · `.wasm` `application/wasm` (the self-hosted decoders under `_decoders/`).
  An unknown extension fails the plan; nothing is ever served as `application/octet-stream` by accident.
- **Integrity:** every PUT sends `x-amz-checksum-sha256` (base64 of the catalogue's sha256), so S3 rejects a corrupt
  upload. The executor re-HEADs the key with `ChecksumMode=ENABLED` and compares.
- **No `Content-Encoding`:** the files are already compressed (meshopt, KTX2 zstd); served raw (§7.1).

## 3. Publish order (the executor)

1. Verify the source: the Release zip's sha256 against `assets.lock.json`, every file against the catalogue (`fetch`
   already does both).
2. PUT the missing objects (parallel, idempotent; a retry re-PUTs the same bytes under the same key).
3. PUT `catalogue-N.json` (immutable).
4. PUT the pointer `catalogue.json` (`max-age=60`). Only now can a client see N.
5. CloudFront: no invalidation for assets (immutable names). The pointer expires in 60 s; SHARD pins the catalogue
   version per realm, so connected clients keep reading N−1 until their realm moves.

**Rollback:** re-PUT the pointer naming N−1. Every N−1 key is still there.

## 4. Retention

Nothing is deleted at publish time. A periodic GC job (INFRA) keeps every key reachable from the last K catalogues
(K = 5, and any catalogue a live realm pins), deletes the rest, and logs what it removed. S3 versioning stays off
(immutable names already give history), and a lifecycle rule aborts incomplete multipart uploads after 1 day.

## 5. Volumes and cost (measured on the current set)

| | Value |
|---|---|
| One catalogue (c35, the last release built) | 9 529 files, 167 MB |
| All published revisions on disk now (c1–c45) | 37 021 files, 795 MB |
| A typical new revision | 30–2 400 bumped files (rev 34: 2 391 descriptors, mostly small JSON) |
| First upload | ~9.5 k PUTs ≈ $0.05; storage < 1 GB ≈ $0.02/month |
| Steady state | tens to a few thousand PUTs per revision: cents |

Transfer to browsers is the real cost (CloudFront, §7.1), not S3.

## 6. Open points (for INFRA / Loïc)

- Bucket and prefix naming, region (same as the server, `eu-west-3`?), the OIDC role scope (`s3:PutObject` +
  `s3:GetObject` + `s3:ListBucket` on the prefix only; no delete for the publish role, delete only for the GC role).
- Whether the Release zip stays the authority once S3 exists (D10 says yes: S3 is a cache of the Release, rebuildable
  from it).
- Per-chunk and per-LOD granularity for streaming (§7.1) is a catalogue concern, not an upload one: this plan uploads
  files, whatever their grouping.
- The decoders (`_decoders/`) are versioned folders, so they are immutable too; they ship with each plan.

## 7. Next step on ASSET's side (on a go)

`asset.py s3-plan` (~1 h, standard library, unit-tested on the fixture catalogue: content types, `--known`
subtraction, byte-stable output, unknown extension fails). Not built yet: the plan format above is what to agree on
first.
