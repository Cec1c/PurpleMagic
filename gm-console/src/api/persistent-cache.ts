const LOCAL_STORAGE_KEY = "purplemagic-swr-v1";
const LOCAL_MAX_ENTRIES = 32;
const LOCAL_MAX_BYTES = 512 * 1024;
const IDB_NAME = "purplemagic-pvf-cache-v1";
const IDB_STORE = "definitions";
const IDB_MAX_ENTRIES = 400;
const IDB_MAX_BYTES = 16 * 1024 * 1024;

type LocalPersistPolicy = {
  maxAge: number;
  tags: string[];
  dashboard?: boolean;
};

type StoredEntry = {
  value: unknown;
  at: number;
  tags: string[];
  generation: string;
  maxAge: number;
  dashboard?: boolean;
};

type StoredBag = {
  v: 1;
  entries: Record<string, StoredEntry>;
};

type DefinitionRecord = {
  key: string;
  generation: string;
  value: unknown;
  at: number;
  bytes: number;
};

const VALID_HASH = /^[a-f0-9]{64}$/;

/** Returns true if two timestamps fall on the same Asia/Shanghai calendar day. */
export function sameShanghaiDay(a: number, b: number): boolean {
  const offset = 8 * 3600 * 1000;
  return Math.floor((a + offset) / 86_400_000) === Math.floor((b + offset) / 86_400_000);
}

/**
 * Validates that a dashboard envelope's observedAt timestamp falls on the same
 * Asia/Shanghai calendar day as `now`. Rejects missing/malformed timestamps.
 */
export function observedDayMatches(value: unknown, now: number): boolean {
  const obs = (value as { data?: { observedAt?: unknown } } | null | undefined)?.data?.observedAt;
  if (typeof obs !== "string" || !obs) return false;
  const parsed = Date.parse(obs);
  if (!Number.isFinite(parsed)) return false;
  return sameShanghaiDay(parsed, now);
}

/**
 * Explicit allowlist of read-only query routes safe to persist in browser
 * localStorage for instant SWR hydration across page reloads.
 * Never persists auth tokens, CSRF tokens, secrets, previews, or receipts.
 */
export function localPersistPolicy(normalizedPath: string): LocalPersistPolicy | undefined {
  const [base, search = ""] = normalizedPath.split("?");
  const params = new URLSearchParams(search);
  if (base === "/api/v1/dashboard" && !search) {
    return { maxAge: 10 * 60_000, tags: ["dashboard"], dashboard: true };
  }
  if (base === "/api/v1/presence" && !search) {
    return { maxAge: 2 * 60_000, tags: ["presence"] };
  }
  if (base === "/api/v1/settings/system" && !search) {
    return { maxAge: 10 * 60_000, tags: ["settings"] };
  }
  if ((base === "/api/v1/accounts" || base === "/api/v1/characters") && !params.get("cursor")) {
    return { maxAge: 5 * 60_000, tags: ["directory", "players"] };
  }
  if (base === "/api/v1/benefits" && !params.get("cursor")) {
    return { maxAge: 10 * 60_000, tags: ["benefits"] };
  }
  if (base === "/api/v1/activities" && !search) {
    return { maxAge: 10 * 60_000, tags: ["activities"] };
  }
  if (/^\/api\/v1\/anti-cheat\/(account-stats|clears)$/.test(base)) {
    return { maxAge: 5 * 60_000, tags: ["moderation"] };
  }
  if (base === "/api/v1/hub/news") {
    return { maxAge: 10 * 60_000, tags: ["news"] };
  }
  return undefined;
}

function getStorage(): Storage | undefined {
  try {
    if (typeof localStorage === "undefined") return undefined;
    if (typeof localStorage.getItem !== "function" || typeof localStorage.setItem !== "function") {
      return undefined;
    }
    return localStorage;
  } catch {
    return undefined;
  }
}

function cloneSafe<T>(value: T): T {
  if (typeof structuredClone === "function") return structuredClone(value);
  return JSON.parse(JSON.stringify(value));
}

export class PersistentCache {
  private idbUnavailable = false;
  constructor(private clock = () => Date.now()) {}

  private readBag(): StoredBag {
    const storage = getStorage();
    if (!storage) return { v: 1, entries: {} };
    try {
      const raw = storage.getItem(LOCAL_STORAGE_KEY);
      if (!raw) return { v: 1, entries: {} };
      const parsed = JSON.parse(raw);
      if (parsed && parsed.v === 1 && parsed.entries && typeof parsed.entries === "object") {
        return parsed as StoredBag;
      }
    } catch {
      // Corrupt or inaccessible storage: fall back cleanly.
    }
    return { v: 1, entries: {} };
  }

  private writeBag(bag: StoredBag): void {
    const storage = getStorage();
    if (!storage) return;
    const keys = Object.keys(bag.entries);
    if (keys.length === 0) {
      try {
        storage.removeItem(LOCAL_STORAGE_KEY);
      } catch {}
      return;
    }
    // Enforce entry count limit by dropping oldest entries first.
    if (keys.length > LOCAL_MAX_ENTRIES) {
      keys
        .sort((a, b) => (bag.entries[a]?.at || 0) - (bag.entries[b]?.at || 0))
        .slice(0, keys.length - LOCAL_MAX_ENTRIES)
        .forEach((k) => delete bag.entries[k]);
    }
    // Enforce serialized byte budget.
    let serialized = JSON.stringify(bag);
    while (serialized.length > LOCAL_MAX_BYTES) {
      const remaining = Object.keys(bag.entries);
      if (remaining.length === 0) break;
      remaining.sort((a, b) => (bag.entries[a]?.at || 0) - (bag.entries[b]?.at || 0));
      delete bag.entries[remaining[0]];
      serialized = JSON.stringify(bag);
    }
    try {
      storage.setItem(LOCAL_STORAGE_KEY, serialized);
    } catch {
      // QuotaExceededError or private mode: clear and give up cleanly.
      try {
        storage.removeItem(LOCAL_STORAGE_KEY);
      } catch {}
    }
  }

  peekLocal<T = any>(normalizedPath: string, generation = ""): T | undefined {
    const policy = localPersistPolicy(normalizedPath);
    if (!policy) return undefined;
    const bag = this.readBag();
    const entry = bag.entries[normalizedPath];
    if (!entry) return undefined;
    const now = this.clock();
    if (now - entry.at >= policy.maxAge) return undefined;
    if (policy.dashboard && (!sameShanghaiDay(entry.at, now) || !observedDayMatches(entry.value, now))) {
      return undefined;
    }
    if (generation && entry.generation && entry.generation !== generation) return undefined;
    return cloneSafe(entry.value) as T;
  }

  putLocal(normalizedPath: string, generation: string, value: unknown): void {
    const policy = localPersistPolicy(normalizedPath);
    if (!policy) return;
    const now = this.clock();
    if (policy.dashboard && !observedDayMatches(value, now)) return;
    const storage = getStorage();
    if (!storage) return;
    const bag = this.readBag();
    bag.entries[normalizedPath] = {
      value,
      at: now,
      tags: policy.tags,
      generation,
      maxAge: policy.maxAge,
      dashboard: policy.dashboard,
    };
    this.writeBag(bag);
  }

  peekAux<T = any>(name: string, maxAge: number): T | undefined {
    const key = "aux:" + name;
    const bag = this.readBag();
    const entry = bag.entries[key];
    if (!entry) return undefined;
    if (this.clock() - entry.at >= maxAge) return undefined;
    return cloneSafe(entry.value) as T;
  }

  putAux(name: string, value: unknown, maxAge: number, tags: string[]): void {
    const storage = getStorage();
    if (!storage) return;
    const bag = this.readBag();
    bag.entries["aux:" + name] = {
      value,
      at: this.clock(),
      tags,
      generation: "",
      maxAge,
    };
    this.writeBag(bag);
  }

  invalidateLocal(tags?: string[]): void {
    const storage = getStorage();
    if (!storage) return;
    if (!tags) {
      try {
        storage.removeItem(LOCAL_STORAGE_KEY);
      } catch {}
      return;
    }
    const bag = this.readBag();
    let changed = false;
    for (const [k, entry] of Object.entries(bag.entries)) {
      if (Array.isArray(entry?.tags) && entry.tags.some((t) => tags.includes(t))) {
        delete bag.entries[k];
        changed = true;
      }
    }
    if (changed) this.writeBag(bag);
  }

  private openDB(): Promise<IDBDatabase | null> {
    if (this.idbUnavailable || typeof indexedDB === "undefined") {
      return Promise.resolve(null);
    }
    return new Promise((resolve) => {
      try {
        const req = indexedDB.open(IDB_NAME, 1);
        req.onupgradeneeded = () => {
          const db = req.result;
          if (!db.objectStoreNames.contains(IDB_STORE)) {
            db.createObjectStore(IDB_STORE, { keyPath: "key" });
          }
        };
        req.onerror = () => {
          this.idbUnavailable = true;
          resolve(null);
        };
        req.onsuccess = () => resolve(req.result);
      } catch {
        this.idbUnavailable = true;
        resolve(null);
      }
    });
  }

  async getDefinition<T = any>(generation: string, normalizedPath: string): Promise<T | undefined> {
    if (!VALID_HASH.test(generation)) return undefined;
    const db = await this.openDB();
    if (!db) return undefined;
    const key = generation + ":" + normalizedPath;
    try {
      return await new Promise<T | undefined>((resolve) => {
        const tx = db.transaction(IDB_STORE, "readonly");
        const req = tx.objectStore(IDB_STORE).get(key);
        req.onsuccess = () => {
          const rec = req.result as DefinitionRecord | undefined;
          if (rec && rec.generation === generation && rec.value !== undefined) {
            resolve(cloneSafe(rec.value) as T);
          } else {
            resolve(undefined);
          }
        };
        req.onerror = () => resolve(undefined);
      });
    } catch {
      return undefined;
    } finally {
      db.close();
    }
  }

  async putDefinition(generation: string, normalizedPath: string, value: unknown): Promise<void> {
    if (!VALID_HASH.test(generation)) return;
    let bytes = 0;
    try {
      bytes = new TextEncoder().encode(JSON.stringify(value)).byteLength;
    } catch {
      return;
    }
    if (bytes > 2 * 1024 * 1024) return;
    const db = await this.openDB();
    if (!db) return;
    const record: DefinitionRecord = {
      key: generation + ":" + normalizedPath,
      generation,
      value,
      at: this.clock(),
      bytes,
    };
    try {
      await new Promise<void>((resolve) => {
        const tx = db.transaction(IDB_STORE, "readwrite");
        const store = tx.objectStore(IDB_STORE);
        store.put(record);
        const allReq = store.getAll();
        allReq.onsuccess = () => {
          const rows = (allReq.result as DefinitionRecord[]) || [];
          let totalBytes = 0;
          const staleOrExcess: DefinitionRecord[] = [];
          const current: DefinitionRecord[] = [];
          for (const row of rows) {
            if (row.generation !== generation) {
              staleOrExcess.push(row);
            } else {
              current.push(row);
              totalBytes += row.bytes || 0;
            }
          }
          if (current.length > IDB_MAX_ENTRIES || totalBytes > IDB_MAX_BYTES) {
            current.sort((a, b) => (a.at || 0) - (b.at || 0));
            while (
              current.length > 0 &&
              (current.length > IDB_MAX_ENTRIES || totalBytes > IDB_MAX_BYTES)
            ) {
              const evicted = current.shift()!;
              totalBytes -= evicted.bytes || 0;
              staleOrExcess.push(evicted);
            }
          }
          for (const row of staleOrExcess) {
            store.delete(row.key);
          }
        };
        tx.oncomplete = () => resolve();
        tx.onerror = () => resolve();
        tx.onabort = () => resolve();
      });
    } catch {
      // Ignore IDB write quota/private-mode errors cleanly.
    } finally {
      db.close();
    }
  }

  async pruneDefinitions(currentGeneration: string): Promise<void> {
    if (!VALID_HASH.test(currentGeneration)) return;
    const db = await this.openDB();
    if (!db) return;
    try {
      await new Promise<void>((resolve) => {
        const tx = db.transaction(IDB_STORE, "readwrite");
        const store = tx.objectStore(IDB_STORE);
        const req = store.getAll();
        req.onsuccess = () => {
          const rows = (req.result as DefinitionRecord[]) || [];
          for (const row of rows) {
            if (row.generation !== currentGeneration) store.delete(row.key);
          }
        };
        tx.oncomplete = () => resolve();
        tx.onerror = () => resolve();
        tx.onabort = () => resolve();
      });
    } catch {} finally {
      db.close();
    }
  }

  async clearDefinitions(): Promise<void> {
    const db = await this.openDB();
    if (!db) return;
    try {
      await new Promise<void>((resolve) => {
        const tx = db.transaction(IDB_STORE, "readwrite");
        tx.objectStore(IDB_STORE).clear();
        tx.oncomplete = () => resolve();
        tx.onerror = () => resolve();
        tx.onabort = () => resolve();
      });
    } catch {} finally {
      db.close();
    }
  }

  clearAll(): void {
    this.invalidateLocal();
    void this.clearDefinitions();
  }
}
