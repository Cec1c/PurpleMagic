import type { ConsoleAPI } from "./console";
import type { DTO } from "./model";
import { bindings, maxQuantity, subLabels, type CatalogItem, type Filters } from "../catalog/model";

export type Facets = { primary: Record<string, number>; sub: Record<string, number> | null; total: number; iconPackRev: string };

export function itemParams(f: Filters, job?: string) {
  const params = new URLSearchParams();
  const usable = f.match ? job : f.job;
  for (const [key, value] of Object.entries({
    q: f.q.trim(), primary: f.category, minLevel: f.min, maxLevel: f.max,
    rarity: f.grades.join(","), usableJob: usable === "shared" ? "-2" : usable,
    attach: f.bindings.join(","), stack: f.stack === "single" ? "non_stackable" : f.stack,
    expiration: f.hideExpired ? "active" : "all",
  })) if (value !== undefined && value !== "") params.set(key, String(value));
  return params.toString();
}

export function catalogItem(v: DTO): CatalogItem {
  const expiration = v.templateExpiration;
  const limit = Number(v.stackLimit);
  return {
    id: Number(v.itemId), name: v.name || v.itemId, primaryCategory: v.primary, subCategory: v.sub,
    subCategoryLabel: v.primary === "avatar" && v.sub === "weapon" ? "武器装扮" : subLabels[v.sub] || v.sub,
    subtype: v.category, kind: v.kind, invalid: !!v.invalid, iconKey: v.iconKey || "",
    rarity: v.rarity ?? -1, level: v.minLevel, usableJobs: v.usableJobLabels || [],
    attachType: v.attachType, attachLabel: bindings[v.attachType] || "未标注",
    stackLimit: v.kind === "equipment" ? 1 : limit > 0 ? Math.min(limit, maxQuantity) : maxQuantity,
    expiration, expired: expiration?.absoluteExpireTime > 0 && expiration.absoluteExpireTime * 1000 <= Date.now(),
  };
}

export async function catalogPage(api: ConsoleAPI, params: string, signal: AbortSignal) {
  const { data } = await api.http.fresh<{ items: DTO[]; total: number }>("/api/v1/items?" + params, signal);
  return { items: data.items.map(catalogItem), total: data.total };
}

export async function facets(api: ConsoleAPI, params: string, signal: AbortSignal) {
  const path = "/api/v1/items/facets" + (params ? "?" + params : "");
  return (await api.http.fresh<Facets>(path, signal)).data;
}

// Keep details scoped to the authenticated adapter and its current PVF generation.
const details = new WeakMap<ConsoleAPI, Map<string, DTO>>();
export async function itemDetail(api: ConsoleAPI, id: number, signal: AbortSignal) {
  const key = api.http.pvfChecksum + "/" + id;
  let cache = details.get(api);
  if (!cache) { cache = new Map(); details.set(api, cache); }
  const value = cache.get(key) ?? (await api.http.get<DTO>("/api/v1/items/" + id, signal)).data;
  if (!signal.aborted) {
    cache.delete(key);
    cache.set(key, value);
    if (cache.size > 200) cache.delete(cache.keys().next().value!);
  }
  return value;
}
