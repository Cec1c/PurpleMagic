import { QueryCache } from "./query-cache";
import { queryKey, queryPolicy, mutationTags } from "./query-policy";
import { PersistentCache } from "./persistent-cache";
export type Envelope<T> = {
  data: T;
  page?: { limit: number; nextCursor?: string };
  requestId?: string;
  error?: { code: string; message: string; retryable: boolean };
};
export type CapabilitiesPayload = {
	gameLine?: string;
	maxLevel?: number;
  features: Record<string, boolean>;
  csrfToken: string;
  pvfChecksum?: string;
  backgroundMail?: boolean;
  backgroundBenefits?: boolean;
};
export class ApiError extends Error {
  constructor(
    message: string,
    public status = 0,
    public code = "network_error",
    public requestId = "",
  ) {
    super(message);
  }
}
export const VISIBILITY_REFRESH_COOLDOWN_MS = 30_000;
export const GENERATION_RECHECK_MS = 300_000;
export function shouldRefreshOnVisibility(
  now: number,
  lastVisibilityRefreshAt: number,
  lastReadAt: number,
  cooldownMs = VISIBILITY_REFRESH_COOLDOWN_MS,
): boolean {
  return now - Math.max(lastVisibilityRefreshAt, lastReadAt) >= cooldownMs;
}
type EpochSnapshot = {
  clear: number;
  tags: [string, number][];
};
export class HttpClient {
  csrf = "";
  readTimeout = 12000;
  writeTimeout = 45000;
  lastReadAt = 0;
  private view = new AbortController();
  private active = 0;
  private waiting = new Set<() => void>();
  readonly cache = new QueryCache();
  readonly persistent = new PersistentCache();
  private generation = "";
  get pvfChecksum() { return this.generation; }
  private generationAt = 0;
  private generationEnabled = false;
  private generationRead?: Promise<void>;
  private generationEpoch = 0;
  private clearEpoch = 0;
  private tagEpochs = new Map<string, number>();
  private keyRevisions = new Map<string, number>();
  private channel?: BroadcastChannel;
  constructor(private fetcher: typeof fetch = (...args) => fetch(...args)) {
    if (typeof window !== "undefined" && typeof BroadcastChannel !== "undefined") {
      this.channel = new BroadcastChannel("purplemagic-query-invalidation-v1");
      this.channel.onmessage = event => {
        if (event.data?.clear === true) {
          this.applyInvalidation(undefined);
        } else if (Array.isArray(event.data?.tags) && event.data.tags.every((t: unknown) => typeof t === "string")) {
          this.applyInvalidation(event.data.tags);
        }
      };
    }
  }
  private captureEpoch(tags?: string[]): EpochSnapshot {
    return {
      clear: this.clearEpoch,
      tags: (tags || []).map((t) => [t, this.tagEpochs.get(t) ?? 0]),
    };
  }
  private epochValid(snap: EpochSnapshot): boolean {
    if (this.clearEpoch !== snap.clear) return false;
    for (const [t, v] of snap.tags) {
      if ((this.tagEpochs.get(t) ?? 0) !== v) return false;
    }
    return true;
  }
  private bumpKeyRevision(fullKey: string): number {
    const next = (this.keyRevisions.get(fullKey) ?? 0) + 1;
    this.keyRevisions.set(fullKey, next);
    return next;
  }
  private wipeStoredCaches() {
    this.lastReadAt = 0;
    this.clearEpoch++;
    this.keyRevisions.clear();
    this.resetGenerationCheck();
    this.persistent.clearAll();
    this.cache.wipeEntries();
  }
  private applyInvalidation(tags?: string[], reason?: unknown) {
    if (!tags) {
      this.clearEpoch++;
      this.keyRevisions.clear();
      this.resetGenerationCheck();
      this.persistent.clearAll();
    } else {
      for (const t of tags) {
        this.tagEpochs.set(t, (this.tagEpochs.get(t) ?? 0) + 1);
      }
      this.persistent.invalidateLocal(tags);
    }
    this.cache.invalidate(tags, reason);
  }
  markStale(tags?: string[]) {
    this.cache.markStale(tags);
  }
  invalidate(tags?: string[], reason?: unknown) {
    this.applyInvalidation(tags, reason);
    this.channel?.postMessage(tags ? { tags } : { clear: true });
  }
  private resetGenerationCheck() {
    this.generationEpoch++;
    this.generationAt = 0;
    this.generationRead = undefined;
  }
  peek<T = any>(path: string) {
    const inMemory = this.cache.peek<Envelope<T>>(this.cacheKey(path), true);
    if (inMemory !== undefined) return inMemory;
    return this.persistent.peekLocal<Envelope<T>>(queryKey(path), this.generation);
  }
  private cacheKey(path: string) { return this.generation + ":" + queryKey(path); }
  private applyGeneration(hash: string) {
    if (!/^[a-f0-9]{64}$/.test(hash)) return false;
    if (this.generation !== hash) {
      if (this.generation) {
        this.clearEpoch++;
        this.keyRevisions.clear();
        this.cache.invalidate();
        this.persistent.invalidateLocal();
      }
      this.generation = hash;
      void this.persistent.pruneDefinitions(hash);
    }
    this.generationAt = Date.now();
    return true;
  }
  private async checkGeneration(blocking = true) {
    if (!this.generationEnabled || Date.now() - this.generationAt < GENERATION_RECHECK_MS) return;
    if (!this.generationRead) {
      const epoch = this.generationEpoch;
      const clearAtStart = this.clearEpoch;
      this.generationRead = this.transport<Envelope<{pvfChecksum:string}>>("/api/v1/query-generation").then(v => {
        if (epoch !== this.generationEpoch || clearAtStart !== this.clearEpoch) {
          throw new DOMException("读取已取消", "AbortError");
        }
        const hash = v.data.pvfChecksum;
        if (!this.applyGeneration(hash)) throw new ApiError("PVF 索引版本暂不可用");
      }).finally(() => { if (epoch === this.generationEpoch) this.generationRead = undefined; });
    }
    if (blocking || !this.generation) {
      await this.generationRead;
    } else {
      // Non-blocking background check when a known generation is already active:
      // never stall cached SWR paint on a generation heartbeat.
      void this.generationRead.catch(() => {});
    }
  }
  cancelReads() {
    this.view.abort();
    this.view = new AbortController();
  }
  clearCache(reason?: unknown) {
    this.lastReadAt = 0;
    this.invalidate(undefined, reason);
  }
  private async acquire(signal: AbortSignal) {
    while (this.active >= 4) {
      await new Promise<void>((resolve, reject) => {
        const cleanup = () => {
          this.waiting.delete(wake);
          signal.removeEventListener("abort", abort);
        };
        const wake = () => {
          cleanup();
          resolve();
        };
        const abort = () => {
          cleanup();
          reject(signal.reason);
        };
        this.waiting.add(wake);
        signal.addEventListener("abort", abort, { once: true });
        if (signal.aborted) abort();
      });
    }
    signal.throwIfAborted();
    this.active++;
    return () => {
      this.active--;
      [...this.waiting].forEach((wake) => wake());
    };
  }
  async raw<T = any>(path: string, method = "GET", body?: unknown, key?: string,
    signal?: AbortSignal, headers: Record<string, string> = {}, timeoutMs?: number): Promise<T> {
    if (["/admin/api/news", "/admin/api/news/entries", "/admin/api/source", "/admin/api/connection"].includes(path)) path = path.replace("/admin/api/", "/api/v1/hub/");
    if (method === "GET") {
      const combined = signal ? AbortSignal.any([this.view.signal, signal]) : this.view.signal;
      combined.throwIfAborted();
      const policy = queryPolicy(path);
      if (policy && !Object.keys(headers).length) {
        const isDefinitions = policy.tags.includes("definitions");
        const normKey = queryKey(path);
        if (this.generationEnabled && Date.now() - this.generationAt >= GENERATION_RECHECK_MS) {
          await this.checkGeneration(isDefinitions || !this.generation);
          combined.throwIfAborted();
        }
        const p = this.generation && isDefinitions
          ? { ...policy, ttl: 86400000, stale: 86400000 } : policy;
        const fullKey = this.cacheKey(path);
        const epochSnap = this.captureEpoch(policy.tags);
        const readRev = this.keyRevisions.get(fullKey) ?? 0;
        if (isDefinitions && this.generation && this.cache.peek<T>(fullKey) === undefined) {
          const idbHit = await this.persistent.getDefinition<T>(this.generation, normKey);
          combined.throwIfAborted();
          if (this.clearEpoch !== epochSnap.clear) {
            throw new DOMException("读取已取消", "AbortError");
          }
          if (idbHit !== undefined && this.epochValid(epochSnap) && (this.keyRevisions.get(fullKey) ?? 0) === readRev) {
            this.cache.seed(fullKey, idbHit, p);
            return idbHit;
          }
        }
        return this.cache.get(fullKey, p,
          async shared => {
            const value = await this.transport<T>(path, method, body, key, shared, headers, timeoutMs);
            if (this.epochValid(epochSnap) && (this.keyRevisions.get(fullKey) ?? 0) === readRev) {
              if (isDefinitions && this.generation) {
                void this.persistent.putDefinition(this.generation, normKey, value);
              } else {
                this.persistent.putLocal(normKey, this.generation, value);
              }
            }
            return value;
          }, combined);
      }
      return this.transport<T>(path, method, body, key, combined, headers, timeoutMs);
    }
    const tags = mutationTags(path);
    this.invalidate(tags);
    try { return await this.transport<T>(path, method, body, key, signal, headers, timeoutMs); }
    finally { this.invalidate(tags); }
  }
  private async transport<T = any>(
    path: string,
    method = "GET",
    body?: unknown,
    key?: string,
    signal?: AbortSignal,
    headers: Record<string, string> = {},
    timeoutMs = method === "GET" ? this.readTimeout : this.writeTimeout,
  ): Promise<T> {
    // Resume stored announcement operations with their original request IDs.
    if (["/admin/api/news", "/admin/api/news/entries", "/admin/api/source", "/admin/api/connection"].includes(path))
      path = path.replace("/admin/api/", "/api/v1/hub/");
    if (!path.startsWith("/api/"))
      throw new Error("接口路径无效");
    const controller = new AbortController();
    const abort = () => controller.abort(signal?.reason);
    signal?.addEventListener("abort", abort, { once: true });
    if (signal?.aborted) abort();
    const timeout = setTimeout(
      () =>
        controller.abort(
          new ApiError(
            method === "GET"
              ? "读取超时，请重试"
              : "等待回执超时，请使用原请求查询回执",
            0,
            "timeout",
          ),
        ),
      timeoutMs,
    );
    const bounded = async <V>(run: () => Promise<V>): Promise<V> => {
      controller.signal.throwIfAborted();
      let stop: () => void = () => {};
      const interrupted = new Promise<never>((_, reject) => {
        stop = () => reject(controller.signal.reason);
        controller.signal.addEventListener("abort", stop, { once: true });
      });
      try {
        return await Promise.race([run(), interrupted]);
      } finally {
        controller.signal.removeEventListener("abort", stop);
      }
    };
    let release: (() => void) | undefined;
    try {
      if (method === "GET") release = await this.acquire(controller.signal);

      let response: Response;
      try {
        response = await bounded(() =>
          this.fetcher(path, {
            method,
            credentials: "same-origin",
            cache: "no-store",
            signal: controller.signal,
            headers: {
              Accept: "application/json",
              ...(method !== "GET"
                ? {
                    "Content-Type": "application/json",
                    "X-CSRF-Token": this.csrf,
                  }
                : {}),
              ...(key ? { "Idempotency-Key": key } : {}),
              ...headers,
            },
            body: body === undefined ? undefined : JSON.stringify(body),
          }),
        );
      } catch (e) {
        if (controller.signal.aborted) throw controller.signal.reason;
        if ((e as Error).name === "AbortError") throw e;
        throw new ApiError("连接中断，可使用原请求重试并查询回执");
      }
      // Wipe stored caches & bump clearEpoch based on HTTP status BEFORE parsing
      // the body so HTML/plain-text 401/403 responses cannot leave cached data behind,
      // while still letting JSON 401 error messages propagate cleanly before aborting flights.
      const isAuthFailure = response.status === 401 || response.status === 403;
      const fallbackAuthErr = () =>
        new ApiError(
          response.status === 401 ? "请先登录管理工作台" : "访问被拒绝",
          response.status,
          response.status === 401 ? "authentication_required" : "forbidden",
        );
      if (isAuthFailure) {
        this.wipeStoredCaches();
      }
      let value: any;
      try {
        value = await bounded(() => response.json());
      } catch (e) {
        if (isAuthFailure) {
          const authErr = fallbackAuthErr();
          this.clearCache(authErr);
          this.cancelReads();
          throw authErr;
        }
        if (controller.signal.aborted) throw controller.signal.reason;
        if ((e as Error).name === "AbortError") throw e;
        throw new ApiError(
          "接口未返回有效数据",
          response.status,
          "invalid_response",
        );
      }
      if (!value || typeof value !== "object") {
        if (isAuthFailure) {
          const authErr = fallbackAuthErr();
          this.clearCache(authErr);
          this.cancelReads();
          throw authErr;
        }
        throw new ApiError(
          "接口未返回有效数据",
          response.status,
          "invalid_response",
        );
      }
      if (
        !response.ok ||
        value.error ||
        value.success === false ||
        value.ok === false
      ) {
        const failure = new ApiError(
          typeof value.error === "string"
            ? value.error
            : value.error?.message || value.message || "请求未完成",
          response.status,
          value.error?.code || "request_failed",
          value.requestId || "",
        );
        if (isAuthFailure) {
          this.clearCache(failure);
          this.cancelReads();
        }
        throw failure;
      }
      if (method === "GET") this.lastReadAt = Date.now();
      return value;
    } finally {
      release?.();
      clearTimeout(timeout);
      signal?.removeEventListener("abort", abort);
    }
  }
  async get<T = any>(path: string, signal?: AbortSignal, timeoutMs?: number) {
    return this.raw<Envelope<T>>(path, "GET", undefined, undefined, signal, {}, timeoutMs);
  }
  async fresh<T = any>(path: string, signal?: AbortSignal, timeoutMs?: number) {
    const combined = signal ? AbortSignal.any([this.view.signal, signal]) : this.view.signal;
    combined.throwIfAborted();
    const policy = queryPolicy(path);
    const normKey = queryKey(path);
    const fullKey = this.cacheKey(path);
    const epochSnap = this.captureEpoch(policy?.tags);
    const freshRev = this.bumpKeyRevision(fullKey);
    const value = await this.transport<Envelope<T>>(
      path,
      "GET",
      undefined,
      undefined,
      combined,
      { "X-GM-Refresh": "1" },
      timeoutMs,
    );
    if (this.clearEpoch !== epochSnap.clear) {
      throw new DOMException("读取已取消", "AbortError");
    }
    if (policy && this.epochValid(epochSnap) && (this.keyRevisions.get(fullKey) ?? 0) === freshRev) {
      const isDefinitions = policy.tags.includes("definitions");
      const p = this.generation && isDefinitions
        ? { ...policy, ttl: 86400000, stale: 86400000 } : policy;
      this.cache.seed(fullKey, value, p);
      if (isDefinitions && this.generation) {
        void this.persistent.putDefinition(this.generation, normKey, value);
      } else {
        this.persistent.putLocal(normKey, this.generation, value);
      }
      // Advance revision on completion so any ordinary GET started while fresh()
      // was in flight cannot overwrite the fresher memory or localStorage value.
      this.bumpKeyRevision(fullKey);
    }
    return value;
  }
  async observe<T = any>(path: string, signal: AbortSignal, apply: (value: Envelope<T>) => void) {
    signal.throwIfAborted();
    const policy = queryPolicy(path);
    const isDefinitions = !!policy?.tags.includes("definitions");
    await this.checkGeneration(isDefinitions || !this.generation);
    signal.throwIfAborted();
    const fresh = this.cache.peek<Envelope<T>>(this.cacheKey(path));
    if (fresh) { apply(fresh); return; }
    const cached = this.peek<T>(path);
    if (cached) apply(cached);
    const value = await this.get<T>(path, signal);
    signal.throwIfAborted();
    apply(value);
  }
  async post<T = any>(path: string, body: unknown, key?: string) {
    return (await this.raw<Envelope<T>>(path, "POST", body, key)).data;
  }
  private applyCapabilities<T extends CapabilitiesPayload>(data: T): T {
    this.csrf = data.csrfToken;
    this.generationEnabled = !!data.features["query.cacheGeneration"];
    if (data.pvfChecksum) {
      this.applyGeneration(data.pvfChecksum);
    }
    return data;
  }
  async capabilities() {
    const { data } = await this.get<CapabilitiesPayload>("/api/v1/capabilities");
    return this.applyCapabilities(data);
  }
  async login(key: string, remember = true) {
    const res = await this.raw<{
      authenticated?: boolean;
      pvfChecksum?: string;
      capabilities?: CapabilitiesPayload;
    }>("/api/auth/login", "POST", { password: key, remember });
    const embedded = res?.capabilities;
    if (
      embedded &&
      typeof embedded === "object" &&
      embedded.features &&
      typeof embedded.features === "object" &&
      typeof embedded.csrfToken === "string" &&
      embedded.csrfToken !== ""
    ) {
      const cap =
        embedded.pvfChecksum || !res.pvfChecksum
          ? embedded
          : { ...embedded, pvfChecksum: res.pvfChecksum };
      return this.applyCapabilities(cap);
    }
    return this.capabilities();
  }
}
export function query(
  path: string,
  params: Record<string, string | number | undefined>,
) {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(params))
    if (v !== undefined && v !== "") q.set(k, String(v));
  return path + "?" + q;
}
export const segment = encodeURIComponent;
export function safeNumber(value: unknown): number {
  const n = Number(value);
  if (value == null || !Number.isSafeInteger(n)) return Number.NaN;
  return n;
}
