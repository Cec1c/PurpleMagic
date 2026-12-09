import test from "node:test";
import assert from "node:assert/strict";
import { createRequire } from "node:module";
import { build } from "esbuild";

async function loadModule(entry, extra = {}) {
  const { outputFiles } = await build({
    entryPoints: [entry],
    bundle: true,
    platform: "node",
    format: "esm",
    write: false,
    ...extra,
  });
  return import(
    "data:text/javascript;base64," +
      Buffer.from(outputFiles[0].text).toString("base64")
  );
}

const { PersistentCache, localPersistPolicy, sameShanghaiDay } =
  await loadModule("src/api/persistent-cache.ts");
const { ConsoleAPI } = await loadModule("src/api/console.ts");
const { DashboardClient } = await loadModule("src/dashboard/client.ts");
const { HttpClient } = await loadModule("src/api/http.ts");
const { queryPolicy, mutationTags } = await loadModule("src/api/query-policy.ts");

function makeMemoryStorage() {
  const map = new Map();
  return {
    map,
    getItem: (k) => (map.has(k) ? map.get(k) : null),
    setItem: (k, v) => map.set(k, String(v)),
    removeItem: (k) => map.delete(k),
    clear: () => map.clear(),
  };
}

const ok = (data) =>
  new Response(JSON.stringify({ data }), {
    status: 200,
    headers: { "Content-Type": "application/json" },
  });

test("localPersistPolicy strictly allowlists read-only endpoints and excludes auth/secrets/previews", () => {
  assert.ok(localPersistPolicy("/api/v1/dashboard"));
  assert.ok(localPersistPolicy("/api/v1/settings/system"));
  assert.ok(localPersistPolicy("/api/v1/accounts?limit=20"));
  assert.equal(localPersistPolicy("/api/v1/accounts?cursor=abc&limit=20"), undefined);
  assert.equal(localPersistPolicy("/api/v1/capabilities"), undefined);
  assert.equal(localPersistPolicy("/api/auth/login"), undefined);
  assert.equal(localPersistPolicy("/api/v1/characters/10/inventory-operations/preview"), undefined);
});

test("PersistentCache hydrates across HttpClient instances, respects Beijing midnight, and wipes on 401/logout", async () => {
  const ls = makeMemoryStorage();
  const ss = makeMemoryStorage();
  const prevLS = globalThis.localStorage;
  const prevSS = globalThis.sessionStorage;
  globalThis.localStorage = ls;
  globalThis.sessionStorage = ss;
  try {
    const hash = "a".repeat(64);
    const snap = {
      observedAt: new Date().toISOString(),
      timezone: "Asia/Shanghai",
      metrics: { accounts: 500, online: 22 },
    };

    // First client loads dashboard & settings -> persisted in localStorage.
    const http1 = new HttpClient(async (path) => {
      if (path === "/api/v1/capabilities") {
        return ok({
          features: { "query.cacheGeneration": true, "system.settings": true },
          csrfToken: "secret-csrf-must-not-persist",
          pvfChecksum: hash,
        });
      }
      if (path === "/api/v1/dashboard") return ok(snap);
      if (path === "/api/v1/settings/system") return ok({ carbonMode: true });
      throw new Error("unexpected " + path);
    });
    await http1.capabilities();
    await http1.get("/api/v1/dashboard");
    await http1.get("/api/v1/settings/system");

    // Ensure CSRF token is never written to localStorage!
    const rawStored = ls.getItem("purplemagic-swr-v1") || "";
    assert.ok(rawStored.includes("500"));
    assert.equal(rawStored.includes("secret-csrf-must-not-persist"), false);

    // Second client (simulating F5 page reload) peeks persisted dashboard & settings at 0ms.
    const http2 = new HttpClient(async () => ok({}));
    const dash2 = new DashboardClient(http2);
    const peeked = dash2.peek();
    assert.equal(peeked.snapshot?.metrics.accounts, 500);
    assert.equal(http2.peek("/api/v1/settings/system")?.data?.carbonMode, true);

    // 401 wipes persisted cache immediately.
    const http3 = new HttpClient(async () =>
      new Response(JSON.stringify({ error: { message: "expired" } }), { status: 401 }),
    );
    await assert.rejects(http3.get("/api/v1/dashboard"));
    assert.equal(ls.getItem("purplemagic-swr-v1"), null);

    // Midnight rollover expires dashboard snapshot even within 10m maxAge (derived from fixture clock).
    let fakeNow = Date.parse("2026-11-27T15:59:50Z"); // 23:59:50 Asia/Shanghai
    const fixtureSnap = { ...snap, observedAt: new Date(fakeNow).toISOString() };
    const pc = new PersistentCache(() => fakeNow);
    pc.putLocal("/api/v1/dashboard", hash, { data: fixtureSnap });
    assert.ok(pc.peekLocal("/api/v1/dashboard", hash));
    fakeNow = Date.parse("2026-11-27T16:00:05Z"); // 00:00:05 next day Asia/Shanghai
    assert.equal(sameShanghaiDay(Date.parse("2026-11-27T15:59:50Z"), fakeNow), false);
    assert.equal(pc.peekLocal("/api/v1/dashboard", hash), undefined);
  } finally {
    globalThis.localStorage = prevLS;
    globalThis.sessionStorage = prevSS;
  }
});

test("capabilities pvfChecksum eliminates startup /api/v1/query-generation roundtrip and non-definitions skip blocking generation check", async () => {
  const hash = "c".repeat(64);
  const paths = [];
  const http = new HttpClient(async (path, init) => {
    paths.push({ path, headers: init?.headers || {} });
    if (path === "/api/v1/capabilities") {
      return ok({
        features: { "query.cacheGeneration": true },
        csrfToken: "tok",
        pvfChecksum: hash,
      });
    }
    if (path === "/api/v1/query-generation") return ok({ pvfChecksum: hash });
    if (path === "/api/v1/dashboard") {
      return ok({
        observedAt: new Date().toISOString(),
        timezone: "Asia/Shanghai",
        metrics: { accounts: 10 },
      });
    }
    return ok({ items: [] });
  });
  await http.capabilities();
  await http.get("/api/v1/items?q=sword");
  assert.equal(
    paths.some((p) => p.path === "/api/v1/query-generation"),
    false,
    "capabilities pvfChecksum should skip extra /query-generation RTT",
  );

  // fresh() sends X-GM-Refresh: 1 header to bypass GMService SWR cache.
  await http.fresh("/api/v1/dashboard");
  const dashCall = paths.find((p) => p.path === "/api/v1/dashboard");
  assert.equal(dashCall?.headers?.["X-GM-Refresh"], "1");
});

test("login hydrates embedded capabilities and pvfChecksum in 1 RTT and falls back cleanly for older backends", async () => {
  const hash = "f".repeat(64);
  const paths = [];
  const http1 = new HttpClient(async (path) => {
    paths.push(path);
    if (path === "/api/auth/login") {
      return new Response(
        JSON.stringify({
          success: true,
          authenticated: true,
          pvfChecksum: hash,
          capabilities: {
            features: { "query.cacheGeneration": true, "system.settings": true },
            csrfToken: "embedded-csrf",
            pvfChecksum: hash,
          },
        }),
        { status: 200, headers: { "Content-Type": "application/json" } },
      );
    }
    return ok({ items: [] });
  });
  const cap1 = await http1.login("fixture-key");
  assert.equal(http1.csrf, "embedded-csrf");
  assert.equal(cap1.pvfChecksum, hash);
  await http1.get("/api/v1/items?q=blade");
  assert.deepEqual(
    paths,
    ["/api/auth/login", "/api/v1/items?q=blade"],
    "embedded login capabilities must skip both /capabilities and /query-generation RTTs",
  );

  // Older backend without embedded capabilities falls back seamlessly to GET /api/v1/capabilities.
  const fallbackPaths = [];
  const http2 = new HttpClient(async (path) => {
    fallbackPaths.push(path);
    if (path === "/api/auth/login") {
      return new Response(JSON.stringify({ success: true, authenticated: true }), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      });
    }
    if (path === "/api/v1/capabilities") {
      return ok({ features: { "system.settings": true }, csrfToken: "fallback-csrf" });
    }
    throw new Error("unexpected " + path);
  });
  const cap2 = await http2.login("fixture-key");
  assert.equal(http2.csrf, "fallback-csrf");
  assert.equal(cap2.features["system.settings"], true);
  assert.deepEqual(fallbackPaths, ["/api/auth/login", "/api/v1/capabilities"]);
});

test("public ban writes invalidate moderation cached reads", async () => {
  const path = "/api/v1/anti-cheat/clears?offset=0&limit=50";
  assert.ok(queryPolicy(path)?.tags.includes("moderation"));
  assert.ok(mutationTags("/api/v1/anti-cheat/bans")?.includes("moderation"));
  let reads = 0;
  const http = new HttpClient(async (url, init) => {
    if (init?.method === "POST") {
      assert.equal(url, "/api/v1/anti-cheat/bans");
      return ok({ saved: true });
    }
    assert.equal(url, path);
    return ok({ rows: [], revision: ++reads });
  });
  try {
    assert.equal((await http.get(path)).data.revision, 1);
    assert.equal((await http.get(path)).data.revision, 1);
    assert.equal(reads, 1);
    await http.post("/api/v1/anti-cheat/bans", { accountId: "fixture-account" });
    assert.equal((await http.get(path)).data.revision, 2);
    assert.equal(reads, 2);
  } finally {
    http.channel?.close();
  }
});

test("boot restores remembered character without aborting concurrent page reads", async () => {
  const ss = makeMemoryStorage();
  const prevSS = globalThis.sessionStorage;
  globalThis.sessionStorage = ss;
  ss.setItem(
    "purplemagic-character-context-v1",
    JSON.stringify({ currentId: "42", recent: [] }),
  );
  try {
    const api = new ConsoleAPI(() => {});
    let releaseDash;
    let dashAborted = false;
    api.http.fetcher = async (path, init) => {
      if (path === "/api/v1/capabilities") {
        return ok({
          features: { "system.settings": true },
          csrfToken: "tok",
          pvfChecksum: "d".repeat(64),
        });
      }
      if (path === "/api/v1/settings/system") return ok({ carbonMode: false });
      if (path === "/api/v1/characters/42") {
        return ok({
          character: {
            characterId: "42",
            accountId: "acc-1",
            accountName: "hero",
            name: "剑魂",
            job: "0",
            growType: 1,
            level: 90,
          },
          online: false,
        });
      }
      if (path === "/api/v1/presence") {
        return ok({ complete: true, characterIds: [], observedAt: "2026-11-27T04:00:00Z" });
      }
      if (path === "/api/v1/dashboard") {
        return new Promise((resolve, reject) => {
          init?.signal?.addEventListener("abort", () => {
            dashAborted = true;
            reject(init.signal.reason || new DOMException("aborted", "AbortError"));
          });
          releaseDash = () =>
            resolve(
              ok({
                observedAt: new Date().toISOString(),
                timezone: "Asia/Shanghai",
                metrics: { accounts: 99 },
              }),
            );
        });
      }
      return ok({});
    };

    // Start dashboard fetch as soon as authenticated publishes, simulating Dashboard mount during boot.
    let dashPromise;
    const origPublish = api.publish.bind(api);
    api.publish = () => {
      origPublish();
      if (api.meta.authenticated && !dashPromise) {
        dashPromise = api.http.get("/api/v1/dashboard");
      }
    };

    await api.boot();
    assert.equal(api.current, "42");
    assert.equal(dashAborted, false, "restoring saved character on boot must not abort active page reads");
    releaseDash?.();
    const dashRes = await dashPromise;
    assert.equal(dashRes.data.metrics.accounts, 99);
  } finally {
    globalThis.sessionStorage = prevSS;
  }
});

test("markStale forces network revalidation while preserving stale snapshot for instant SWR paint", async () => {
  const api = new ConsoleAPI(() => {});
  let version = 0;
  api.http.fetcher = async () => ok({ version: ++version });
  const first = await api.http.get("/api/v1/accounts?limit=20");
  assert.equal(first.data.version, 1);

  api.http.markStale(["directory"]);
  // Stale snapshot is still available for immediate paint via peek().
  assert.equal(api.http.peek("/api/v1/accounts?limit=20")?.data.version, 1);
  // Fresh read revalidates over network and updates to version 2.
  const second = await api.http.get("/api/v1/accounts?limit=20");
  assert.equal(second.data.version, 2);
});

test("non-JSON 403/401 wipes persisted caches before body parsing and aborts late fresh() reads", async () => {
  const ls = makeMemoryStorage();
  const prevLS = globalThis.localStorage;
  globalThis.localStorage = ls;
  try {
    let releaseFresh;
    let mode = "ok";
    const http = new HttpClient(async (path, init) => {
      if (mode === "html403") {
        return new Response("<html>Forbidden</html>", {
          status: 403,
          headers: { "Content-Type": "text/html" },
        });
      }
      if (init?.headers?.["X-GM-Refresh"] === "1") {
        return new Promise((resolve) => {
          releaseFresh = () =>
            resolve(
              ok({
                observedAt: new Date().toISOString(),
                timezone: "Asia/Shanghai",
                metrics: { accounts: 777 },
              }),
            );
        });
      }
      return ok({
        observedAt: new Date().toISOString(),
        timezone: "Asia/Shanghai",
        metrics: { accounts: 123 },
      });
    });

    await http.get("/api/v1/dashboard");
    assert.ok(ls.getItem("purplemagic-swr-v1")?.includes("123"));

    // Start an in-flight fresh() read, wait until it enters fetcher, then trigger non-JSON 403 ->
    // cache must wipe immediately and late fresh() must NOT repopulate memory or localStorage.
    const lateFresh = http.fresh("/api/v1/dashboard");
    await new Promise((r) => setTimeout(r, 0));
    mode = "html403";
    await assert.rejects(http.get("/api/v1/accounts?limit=20"), (e) => e.status === 403);
    assert.equal(ls.getItem("purplemagic-swr-v1"), null, "non-JSON 403 must wipe localStorage before JSON parse");
    assert.equal(http.peek("/api/v1/dashboard"), undefined);

    releaseFresh?.();
    await assert.rejects(lateFresh, { name: "AbortError" });
    assert.equal(ls.getItem("purplemagic-swr-v1"), null, "late fresh() must not repopulate cleared localStorage");
    assert.equal(http.peek("/api/v1/dashboard"), undefined, "late fresh() must not repopulate cleared memory");
  } finally {
    globalThis.localStorage = prevLS;
  }
});

test("older in-flight GET cannot overwrite a newer explicit fresh() result", async () => {
  const ls = makeMemoryStorage();
  const prevLS = globalThis.localStorage;
  globalThis.localStorage = ls;
  try {
    let releaseOldGet;
    const http = new HttpClient(async (_path, init) => {
      if (init?.headers?.["X-GM-Refresh"] === "1") {
        return ok({ carbonMode: true, version: 2 });
      }
      return new Promise((resolve) => {
        releaseOldGet = () => resolve(ok({ carbonMode: false, version: 1 }));
      });
    });

    const slowGet = http.get("/api/v1/settings/system");
    const fastFresh = await http.fresh("/api/v1/settings/system");
    assert.equal(fastFresh.data.version, 2);

    releaseOldGet?.();
    await slowGet;
    assert.equal(http.peek("/api/v1/settings/system")?.data.version, 2, "older GET must not clobber newer fresh() in memory");
    assert.ok(ls.getItem("purplemagic-swr-v1")?.includes('"version":2'), "older GET must not clobber newer fresh() in localStorage");

    // Sequence: fresh() starts -> ordinary GET starts -> fresh() finishes -> ordinary GET finishes.
    let releaseFresh2;
    let releaseOverlapGet;
    const http2 = new HttpClient(async (_path, init) => {
      if (init?.headers?.["X-GM-Refresh"] === "1") {
        return new Promise((resolve) => {
          releaseFresh2 = () => resolve(ok({ carbonMode: true, version: 20 }));
        });
      }
      return new Promise((resolve) => {
        releaseOverlapGet = () => resolve(ok({ carbonMode: false, version: 10 }));
      });
    });
    const f2 = http2.fresh("/api/v1/settings/system");
    await new Promise((r) => setTimeout(r, 0));
    const g2 = http2.get("/api/v1/settings/system");
    await new Promise((r) => setTimeout(r, 0));
    releaseFresh2?.();
    await f2;
    releaseOverlapGet?.();
    await g2;
    assert.equal(http2.peek("/api/v1/settings/system")?.data.version, 20, "overlapping GET started during fresh() must not clobber memory");
    assert.ok(ls.getItem("purplemagic-swr-v1")?.includes('"version":20'), "overlapping GET started during fresh() must not clobber localStorage");
  } finally {
    globalThis.localStorage = prevLS;
  }
});

test("JSON null 401 response and in-flight GET during 401 body parse never leave cached data in memory or localStorage", async () => {
  const ls = makeMemoryStorage();
  const prevLS = globalThis.localStorage;
  globalThis.localStorage = ls;
  try {
    let releaseBody;
    let releasePendingGet;
    const http = new HttpClient(async (path) => {
      if (path === "/api/v1/accounts?limit=20") {
        return new Promise((resolve) => {
          releasePendingGet = () => resolve(ok([{ accountId: "1", name: "leaked" }]));
        });
      }
      return {
        status: 401,
        ok: false,
        json: () => new Promise((resolve) => { releaseBody = () => resolve(null); }),
      };
    });

    const pendingGet = http.get("/api/v1/accounts?limit=20");
    await new Promise((r) => setTimeout(r, 0));
    const failing401 = http.get("/api/v1/capabilities");
    await new Promise((r) => setTimeout(r, 0));

    // Pending GET finishes AFTER 401 headers arrived (while 401 JSON body is still pending).
    releasePendingGet?.();
    await pendingGet;
    assert.equal(http.peek("/api/v1/accounts?limit=20"), undefined, "GET finishing while 401 body is pending must not repopulate memory");
    assert.equal(ls.getItem("purplemagic-swr-v1"), null, "GET finishing while 401 body is pending must not repopulate localStorage");

    // 401 resolves with JSON null body -> still throws 401 ApiError and keeps caches wiped.
    releaseBody?.();
    await assert.rejects(failing401, (e) => e.status === 401);
    assert.equal(http.peek("/api/v1/accounts?limit=20"), undefined);
    assert.equal(ls.getItem("purplemagic-swr-v1"), null);
  } finally {
    globalThis.localStorage = prevLS;
  }
});

test("in-memory QueryCache also rejects dashboard snapshots crossing Beijing midnight", async () => {
  const { QueryCache } = await loadModule("src/api/query-cache.ts");
  let fakeNow = Date.parse("2026-11-27T15:59:50Z"); // 23:59:50 Asia/Shanghai
  const qc = new QueryCache(200, 32 * 1024 * 1024, () => fakeNow);
  const policy = queryPolicy("/api/v1/dashboard");
  assert.equal(policy.dayBoundary, true);
  await qc.get(
    ":/api/v1/dashboard",
    policy,
    async () => ({ data: { observedAt: "2026-11-27T15:59:50Z", metrics: { accounts: 55 } } }),
    new AbortController().signal,
  );
  assert.ok(qc.peek(":/api/v1/dashboard"));
  fakeNow = Date.parse("2026-11-27T16:00:05Z"); // 00:00:05 next day Asia/Shanghai
  assert.equal(qc.peek(":/api/v1/dashboard"), undefined);
  assert.equal(qc.peek(":/api/v1/dashboard", true), undefined);
});

test("production lazy page-modules exports all sections, preloadSection, and ChunkErrorBoundary", async () => {
  const loadCjs = async (entry) => {
    const { outputFiles } = await build({
      entryPoints: [entry],
      bundle: true,
      platform: "node",
      format: "cjs",
      write: false,
      packages: "external",
      loader: { ".css": "empty" },
    });
    const mod = { exports: {} };
    new Function("require", "module", "exports", outputFiles[0].text)(
      createRequire(import.meta.url),
      mod,
      mod.exports,
    );
    return mod.exports;
  };
  const lazyMod = await loadCjs("src/pages/page-modules.lazy.ts");
  for (const name of [
    "Dashboard",
    "Inventory",
    "Players",
    "PlayerPicker",
    "MailPage",
    "QuestPage",
    "GmPage",
    "AntiCheatPage",
    "ActivitiesPage",
    "BenefitsPage",
    "SystemSettings",
    "Settings",
    "AccountManagerModal",
  ]) {
    assert.ok(lazyMod[name], `missing lazy export ${name}`);
  }
  assert.equal(lazyMod.syncFixtures, null);
  assert.equal(typeof lazyMod.preloadSection, "function");
  assert.equal(typeof lazyMod.loadDemoFixtures, "function");
  const boundaryMod = await loadCjs("src/ChunkErrorBoundary.tsx");
  assert.equal(typeof boundaryMod.ChunkErrorBoundary, "function");
});
