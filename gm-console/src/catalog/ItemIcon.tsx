import { createContext, useContext, useEffect, useState, type CSSProperties, type ReactNode } from "react";
import { Blocks, Boxes, FlaskConical, Gem, Gift, Package, PawPrint, ScrollText, Shirt, Swords, Wrench, type LucideIcon } from "lucide-react";
import { useLive } from "../api/context";
import { facets } from "../api/catalog";
import type { CatalogItem } from "./model";

export const symbols: Record<string, LucideIcon> = {
  all: Boxes, equipment: Swords, consumable: FlaskConical, material: Blocks,
  box: Gift, enchant: Gem, profession: Wrench, avatar: Shirt, pet: PawPrint,
  other: ScrollText,
};

export function grade(item: CatalogItem) {
  return { "--grade": "var(--grade-" + item.rarity + ", var(--text-2))" } as CSSProperties;
}

const Revision = createContext("");
export function IconProvider({ children }: { children: ReactNode }) {
  const api = useLive();
  const [rev, setRev] = useState("");
  const generation = api?.http.pvfChecksum;
  const enabled = api?.meta.authenticated && api.meta.gameLine !== "s5a9" && api.meta.features["items.read"];
  useEffect(() => {
    setRev("");
    if (!enabled || !api) return;
    const controller = new AbortController();
    void facets(api, "", controller.signal).then(v => {
      if (!controller.signal.aborted) setRev(v.iconPackRev);
    }).catch(() => { /* Icon availability is independent of the active page. */ });
    return () => controller.abort();
  }, [api, generation, enabled]);
  return <Revision.Provider value={rev}>{children}</Revision.Provider>;
}

type IconProps = {
  item?: CatalogItem;
  id?: string;
  iconKey?: string;
  rarity?: number;
};
export function ItemIcon({ item, id, iconKey = item?.iconKey, rarity = item?.rarity }: IconProps) {
  const rev = useContext(Revision);
  const [failed, setFailed] = useState("");
  const Fallback = symbols[item?.primaryCategory ?? ""] ?? Package;
  // An explicit empty hash is a known miss. Only ID-only projections use the revision route.
  const path = iconKey !== undefined
    ? (/^[0-9a-f]{16}$/.test(iconKey) ? "h/" + iconKey : "")
    : (rev && id && /^[1-9]\d*$/.test(id) ? "i/" + rev + "/" + id : "");
  return <span className="ci-icon" style={{ "--grade": "var(--grade-" + (rarity ?? -1) + ", var(--text-2))" } as CSSProperties}>
    {path && path !== failed
      ? <img src={"/console/icons/" + path + ".webp"} alt="" width="28" height="28" loading="lazy"
          decoding="async" onError={() => setFailed(path)} />
      : <Fallback size={17} aria-label="物品图标" />}
  </span>;
}
