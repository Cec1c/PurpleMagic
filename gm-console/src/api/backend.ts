export function backendMetadata(cap: { gameLine?: string; maxLevel?: number; pvfChecksum?: string }) {
  return {
    gameLine: cap.gameLine === "s5a9" ? "s5a9" as const : "s5a3" as const,
    maxLevel: Number.isInteger(cap.maxLevel) && cap.maxLevel! > 0 && cap.maxLevel! <= 255 ? cap.maxLevel! : 90,
    pvfChecksum: cap.pvfChecksum || "",
  };
}

export type NativeOperation = { path: string; body: Record<string, unknown>; label: string; key: string; createdAt: number; ephemeral?: boolean };
// A new confirmation creates a new key. Retrying the same object preserves its
// body/key, including after a lost response. Password operations stay in memory.
export function nativeOperation(path: string, body: Record<string, unknown>, label: string, ephemeral = false): NativeOperation {
  return { path, body: structuredClone(body), label, key: crypto.randomUUID(), createdAt: Date.now(), ephemeral };
}

export function nativeOperationExpired(operation: NativeOperation, now = Date.now()): boolean {
  return !Number.isFinite(operation.createdAt) || now < operation.createdAt || now - operation.createdAt >= 15 * 60 * 1000;
}
