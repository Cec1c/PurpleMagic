# Cloud delivery provider selection

Published launcher bundles and content blobs can use OpenList as the primary
provider and Baidu as the backup. Both providers resolve the same registered
SHA-256 and transfer size. Provider selection does not publish new objects or
change the signed content identity.

GET requests may send one `X-DNF90-Cloud-Provider` header:

| Value | Behavior when cloud delivery is configured |
| --- | --- |
| Absent, empty, or `auto` | Prefer OpenList; use Baidu if the primary is unavailable. A Baidu-only configuration remains supported. |
| `primary` | Use only OpenList; return 503 when unavailable or unconfigured. |
| `backup` | Use only Baidu; return 503 when unavailable, unconfigured, unregistered, or lacking `baidu-v1` capability. |

Unknown values, comma lists, whitespace variants, and repeated provider headers
return 400. Valid HEAD requests keep returning the published object's size and
ETag without resolving either provider. With neither provider configured, the
existing direct-origin delivery mode remains unchanged.

Successful redirects include `X-DNF90-Cloud-Provider-Used: openlist` or `baidu`.
The existing legacy APP upgrade bridge reports `bridge` on successful responses;
it remains restricted to the original incompatible-client APP route and never
serves content blobs. Error responses contain no provider-used or redirect
location header. Cloud responses are private/no-store and vary by provider,
transport capability, and refresh headers. Configured cloud delivery failures
return 503 with Retry-After rather than serving origin bytes.

## Existing clients

A client that omits the provider header, sends `X-DNF90-Refresh-Link: 1`, and
negotiates `X-DNF90-Bundle-Transport: baidu-v1` first tries Baidu when the exact
hash/size is registered. The gateway resolves the URL before writing the
redirect. A resolution failure continues through the primary provider and the
existing APP bridge rules. Explicit empty, auto, or primary selections do not
activate this legacy preference; explicit backup stays exclusive.

Refresh requests do not identify the previous provider or the failure reason.
If a Baidu URL resolves successfully but its download endpoint subsequently
fails, this legacy signal cannot guarantee a return to OpenList. New clients
can select primary or backup explicitly. Routing decisions are per request and
per immutable object; an unmapped backup object does not disable other objects.

`baidudelivery.Resolver.Has` checks the in-memory registry under its existing
mutex. It neither performs network resolution nor establishes provider health.
Credentials, provider URL validation, resolver singleflight/cooldown, signed
publication checks, and final client hash verification retain their existing
contracts.
