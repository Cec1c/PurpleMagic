import { useEffect, useLayoutEffect, useRef, useState, type CSSProperties, type ReactNode } from "react";
import { createPortal } from "react-dom";
import { Minus, Plus } from "lucide-react";
import { itemRarities } from "../domain";
import { Modal } from "../ui";
import { attributeNames, maxQuantity, duration, stackLabel, type CatalogItem } from "./model";
import { ItemIcon, grade } from "./ItemIcon";
import { useLive } from "../api/context";
import { itemDetail } from "../api/catalog";
import type { DTO } from "../api/model";

export function Binding({ item }: { item: CatalogItem }) {
  return <span className="ci-bind" data-bind={item.attachType}>{item.attachLabel}</span>;
}

export function jobs(item: CatalogItem) {
  return item.usableJobs.join(" / ") || "全职业";
}

function Details({ item }: { item: CatalogItem }) {
  const api = useLive();
  const [data, setData] = useState<DTO>();
  useEffect(() => {
    if (!api) return;
    const controller = new AbortController();
    const signal = controller.signal;
    void itemDetail(api, item.id, signal).then(v => { if (!signal.aborted) setData(v); })
      .catch(() => { if (!signal.aborted) setData({ error: true }); });
    return () => controller.abort();
  }, [api, item.id]);
  return <div className="ci-details" style={grade(item)}>
    <div className="ci-detail-name"><ItemIcon item={item} />
      <div><strong>{item.name}</strong><small>#{item.id}</small></div>
    </div>
    <p className="ci-grade">{itemRarities[item.rarity] ?? "未标注"} · {item.subCategoryLabel}
      {item.level > 0 && " · Lv." + item.level}</p>
    <p>{jobs(item)}</p>
    <div className="ci-detail-bind"><Binding item={item} />{duration(item)}<span>{stackLabel(item.stackLimit)}</span></div>
    <div className="ci-attributes">
      {!data ? <p role="status">正在读取物品详情</p> : data.error ? <p>详情暂时无法读取</p> : <>
        {data.texts?.map((v: DTO, i: number) => <p key={i} className="ci-detail-full">{v.text}</p>)}
        {data.attributes?.map((v: DTO, i: number) => <p key={i} className="stat">
          {v.label || attributeNames[v.name] || v.name} · {v.display ?? v.value ?? v.values?.join(" / ")}
        </p>)}
      </>}
    </div>
  </div>;
}

function Tooltip({ item, anchor }: { item: CatalogItem; anchor: HTMLElement }) {
  const ref = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const el = ref.current!;
    const box = anchor.getBoundingClientRect();
    function place() {
      const { width, height } = el.getBoundingClientRect();
      const left = box.right + 8 + width <= innerWidth - 12 ? box.right + 8 : box.left - width - 8;
      el.style.left = Math.max(12, Math.min(left, innerWidth - width - 12)) + "px";
      el.style.top = Math.max(12, Math.min(box.top - 40, innerHeight - height - 12)) + "px";
    }
    const observer = new ResizeObserver(place);
    observer.observe(el);
    place();
    return () => observer.disconnect();
  }, [anchor, item]);
  return createPortal(<div className="ci-tooltip" role="tooltip" ref={ref} style={grade(item)}>
    <Details item={item} />
  </div>, document.body);
}

export function ItemTrigger({ item, children }: { item: CatalogItem; children: ReactNode }) {
  const ref = useRef<HTMLButtonElement>(null);
  const [mode, setMode] = useState<"idle" | "waiting" | "hover" | "detail">("idle");
  function hide() { setMode(m => m === "detail" ? m : "idle"); }
  useEffect(() => {
    if (mode !== "waiting" && mode !== "hover") return;
    const timer = mode === "waiting" ? window.setTimeout(() => setMode("hover"), 180) : undefined;
    const onKey = (e: KeyboardEvent) => { if (e.key === "Escape") hide(); };
    window.addEventListener("scroll", hide, true);
    window.addEventListener("resize", hide);
    window.addEventListener("keydown", onKey);
    return () => {
      window.clearTimeout(timer);
      window.removeEventListener("scroll", hide, true);
      window.removeEventListener("resize", hide);
      window.removeEventListener("keydown", onKey);
    };
  }, [mode]);
  return <>
    <button type="button" className="ci-name" ref={ref} aria-label={"查看 " + item.name}
      onPointerEnter={e => { if (e.pointerType === "mouse") setMode("waiting"); }}
      onFocus={e => { if (e.target.matches(":focus-visible")) setMode("waiting"); }}
      onPointerLeave={hide} onBlur={hide} onClick={() => setMode("detail")}>
      <ItemIcon item={item} />{children}
    </button>
    {mode === "hover" && ref.current && <Tooltip item={item} anchor={ref.current} />}
    {mode === "detail" && <Modal title="物品详情" onClose={() => setMode("idle")}><Details item={item} /></Modal>}
  </>;
}

export function Quantity({ name, value, set }: { name: string; value: number; set: (n: number) => void }) {
  const [empty, setEmpty] = useState(false);
  function change(n: number) {
    setEmpty(false);
    set(Math.min(maxQuantity, Math.max(1, n)));
  }
  return <div className="ci-qty">
    <button aria-label={"减少" + name} disabled={value === 1} onClick={() => change(value - 1)}><Minus size={12} /></button>
    <input inputMode="numeric" aria-label={name + "数量"} value={empty ? "" : value}
      role="spinbutton" aria-valuemin={1} aria-valuemax={maxQuantity} aria-valuenow={value}
      onKeyDown={e => {
        if (e.key !== "ArrowUp" && e.key !== "ArrowDown") return;
        e.preventDefault();
        change(value + (e.key === "ArrowUp" ? 1 : -1));
      }}
      title={String(value)} onFocus={e => e.target.select()}
      onChange={e => {
        const next = e.target.value;
        if (!next) { setEmpty(true); return; }
        if (/^\d+$/.test(next)) change(Number(next));
      }} onBlur={() => setEmpty(false)} />
    <button aria-label={"增加" + name} disabled={value >= maxQuantity} onClick={() => change(value + 1)}><Plus size={12} /></button>
  </div>;
}
