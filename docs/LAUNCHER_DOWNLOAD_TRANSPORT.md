# Launcher download transport

`DownloadTransportPolicy` is part of the trusted embedded profile and signed
bootstrap profile. Missing or null values normalize to `""`; `""` and
`"direct-or-cloud"` permit a validated direct 200/206 response for self-hosted
installations. `"cloud-only"` requires a redirect to an allowed cloud provider
before any response body is read or written. Unknown policy values are rejected.
Either trusted profile can require cloud-only; a bootstrap cannot loosen an
embedded requirement. Local preferences and environment variables do not select
this policy. A cloud-only gateway must configure a cloud provider.

All download attempts retain both cloud capability headers. Refresh is requested
only after a valid provider redirect followed by a provider transfer failure,
idle timeout or slow-stream cancellation. Gateway 429/503 responses do not request
a fresh provider link. Valid Retry-After seconds and HTTP dates are lower bounds;
only nonnegative jitter is added. A wait exceeding 120 seconds or the remaining
download budget terminates the transfer without an early retry.

The periodic monotonic watchdog starts a full 15-second rate window after a
10-second warmup. Below 32 KiB/s, with more than 512 KiB remaining, it cancels the
pending read and retains the partial file for Range recovery. At least 256 KiB
per attempt resets the zero-progress counter. Transfers stop at six failures
without meaningful progress, six slow switches, 20 attempts or 30 minutes.
User cancellation and integrity failures are handled separately; invalid data is
discarded, and network errors contain no signed provider URL.

When cloud delivery is configured, published blob and launcher-bundle GETs return
307 or 503, including requests with missing or incorrect capability headers.
Published HEADs return 200 without a body. Unknown or unpublished objects remain
404. Bootstrap GET/HEAD routes retain their signed small-manifest behavior.
OpenList uses one flight per hash, a 60-second cache, five-second fresh-success
protection and a three-second failure cooldown. Baidu keeps provider I/O and
credential persistence outside its cache lock and merges concurrent OAuth renewal.

## Release checks

- Confirm the minimum supported launcher version and signed bootstrap policy for
  each supported channel. Headerless clients older than 1.0.16 are retired by
  cloud-only bundle routing; this change is not transparent to those clients.
- Provide and verify a high-bandwidth public edge installation page so retired
  clients can install a supported launcher over their existing installation.
- Verify both capability headers, gateway 307, provider Range 206, full size and
  SHA256, and a second update plan requiring no downloads before release.
- Validate ordinary direct 200/206 self-hosting, cloud-only refusal before body
  access, bootstrap/HEAD/404 behavior and provider failure/cancellation paths.
- Keep runtime profiles, provider credentials and signed URLs outside Git.

This document specifies behavior and release gates; local tests do not establish
publication or deployment.
