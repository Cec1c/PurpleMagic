import { useEffect, useRef, useState } from "react";
import {
  ChevronLeft, ChevronRight, LayoutGrid, List, ListFilter, Plus, RotateCcw,
  Rows3, Search, SearchX, Star, X, Zap,
} from "lucide-react";
import { itemRarities, jobNames } from "../domain";
import { IconButton } from "../ui";
import { grade, symbols } from "./ItemIcon";
import { useLive } from "../api/context";
import { facets, catalogPage, itemParams, type Facets } from "../api/catalog";
import { Binding, ItemTrigger, jobs, Quantity } from "./Item";
import {
  changeCategory, duration, categories, bindings, subLabels, initialFilters, slotCount, slotUsage, stackLabel, toggle,
  type CatalogItem, type Filters, type Line, type Order, type Recipient, type Shortcuts,
} from "./model";

type Props = {
  mode?: "mail" | "library" | "benefit";
  inspect?: (id: string) => void;
  writable: boolean;
  recipient?: Recipient;
  chooseCharacter: (afterChoose: () => void) => void;
  compact?: boolean;
  toggleDensity?: () => void;
  shortcuts?: Shortcuts;
  favorite?: (id: number) => void;
  add: (line: Line) => void;
  quick?: (line: Line) => void;
};

const pageSize = 50;
const stackOptions = [["all", "全部"], ["stackable", "可堆叠"], ["single", "不可堆叠"]] as const;

export function UnifiedItemCatalog({ mode = "mail", inspect, writable, recipient, chooseCharacter, compact, toggleDensity, shortcuts, favorite, add, quick }: Props) {
  const [f, setFilters] = useState(mode === "mail" ? initialFilters : { ...initialFilters, category: "all" });
  const [page, setPage] = useState(0);
  const [order, setOrder] = useState<Order>("mix");
  const [grid, setGrid] = useState(false);
  const [qty, setQty] = useState<Record<number, number>>({});
  const [expanded, setExpanded] = useState(true);
  const search = useRef<HTMLInputElement>(null);
  const scroll = useRef<HTMLDivElement>(null);
  const api = useLive();
  const [rows, setRows] = useState<{items: CatalogItem[]; total: number}>({ items: [], total: 0 });
  const [groups, setGroups] = useState<Facets>();
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [retry, setRetry] = useState(0);
  const counts = new Map(Object.entries(groups?.primary || {}));
  counts.set("all", groups?.total ?? 0);
  const subCounts = new Map(Object.entries(groups?.sub || {}));
  const subs = new Map([...subCounts.keys()].map(id => [id, f.category === "avatar" && id === "weapon" ? "武器装扮" : subLabels[id] || id]));
  const { items, total } = rows;
  const pages = Math.max(1, Math.ceil(total / pageSize));
  const current = Math.min(page, pages - 1);
  const first = current * pageSize;
  const params = itemParams(f, recipient?.jobCode);
  const allowed = api?.meta.authenticated && api.meta.features["items.read"];
  const equipment = f.category === "equipment";
  const withJob = equipment || f.category === "avatar";
  const invalidLevel = f.min !== "" && f.max !== "" && Number(f.min) > Number(f.max);
  const active = categories.find(c => c.id === f.category)!;

  useEffect(() => {
    if (!api || !allowed || invalidLevel) return;
    setGroups(undefined);
    const abort = new AbortController();
    const timer = setTimeout(() => {
      void facets(api, params, abort.signal).then(v => { if (!abort.signal.aborted) setGroups(v); })
        .catch(e => { if (!abort.signal.aborted) setError(e.message); });
    }, 160);
    return () => { clearTimeout(timer); abort.abort(); };
  }, [api, allowed, params, invalidLevel, retry]);
  useEffect(() => {
    setError("");
    setRows({ items: [], total: 0 });
    setLoading(!invalidLevel);
    if (!api || !allowed || invalidLevel) return;
    const abort = new AbortController();
    const timer = setTimeout(() => {
      const query = new URLSearchParams(params);
      if (f.sub) query.set("sub", f.sub);
      query.set("sort", order);
      query.set("offset", String(page * pageSize));
      query.set("limit", String(pageSize));
      void catalogPage(api, query.toString(), abort.signal).then(v => {
        if (abort.signal.aborted) return;
        if (page && v.total <= page * pageSize) setPage(0);
        else setRows(v);
      }).catch(e => { if (!abort.signal.aborted) setError(e.message); })
        .finally(() => { if (!abort.signal.aborted) setLoading(false); });
    }, 160);
    return () => { clearTimeout(timer); abort.abort(); };
  }, [api, allowed, params, f.sub, order, page, invalidLevel, retry]);

  useEffect(() => {
    function hotkey(e: KeyboardEvent) {
      if (e.key !== "/" || e.ctrlKey || e.metaKey || e.altKey || document.querySelector("dialog[open]") ||
          (e.target instanceof Element && e.target.closest("input,textarea,select"))) return;
      e.preventDefault();
      search.current?.focus();
    }
    window.addEventListener("keydown", hotkey);
    return () => window.removeEventListener("keydown", hotkey);
  }, []);
  useEffect(() => { scroll.current?.scrollTo(0, 0); }, [current, f, recipient, order, grid]);
  useEffect(() => { if (f.match) setPage(0); }, [recipient?.jobCode, f.match]);

  if (!allowed) return <p role="status">当前会话无法读取物品目录</p>;

  function update(next: Partial<Filters>) {
    setPage(0);
    setFilters({ ...f, ...next });
  }
  function reset() { update({ ...initialFilters, category: f.category }); }

  function levelInput(which: "min" | "max", label: string) {
    return <input inputMode="numeric" aria-label={label} placeholder={label.slice(0, 2)} value={f[which]}
      aria-invalid={invalidLevel} onChange={e => {
        if (/^\d{0,3}$/.test(e.target.value)) update({ [which]: e.target.value });
      }} />;
  }

  return <section className="ci-center glass" aria-label="统一物品目录">
      <div className="ci-tools">
        <h1>物品目录</h1>
        <div className="ci-search">
          <Search size={16} />
          <input ref={search} aria-label="搜索物品名称或 ID" placeholder="搜索物品名称或 ID" value={f.q}
            onChange={e => update({ q: e.target.value })} onKeyDown={e => { if (e.key === "Escape") update({ q: "" }); }} />
          {f.q ? <IconButton label="清除搜索" onClick={() => { update({ q: "" }); search.current?.focus(); }}><X size={15} /></IconButton> : <kbd>/</kbd>}
        </div>
        <div className="ci-group">
          <button title="列表视图" aria-label="列表视图" aria-pressed={!grid} onClick={() => setGrid(false)}><List size={17} /></button>
          <button title="网格视图" aria-label="网格视图" aria-pressed={grid} onClick={() => setGrid(true)}><LayoutGrid size={16} /></button>
        </div>
        <button className="ci-tool" title={compact ? "常规密度" : "紧凑密度"} aria-label="紧凑密度"
          aria-pressed={compact} onClick={toggleDensity}><Rows3 size={17} /></button>
        <button className="ci-tool" aria-label="切换筛选区" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
          <ListFilter size={16} /><span>筛选</span>
        </button>
      </div>
      <nav className="ci-nav-list" aria-label="物品分类">
        {categories.map(c => {
          const Icon = symbols[c.id] ?? symbols.all;
          return <button key={c.id} data-category={c.id} aria-pressed={f.category === c.id}
            onClick={() => {
              if (c.id !== f.category) update(changeCategory(f, c.id));
            }}>
            <span><Icon size={16} />{counts.get(c.id)}</span><b>{c.label}</b>
          </button>;
        })}
      </nav>
      {expanded && <div className="ci-filters" key={f.category}>
        {!!subs.size && <div className="ci-filter">
          <span>{equipment ? "部位" : "细分"}</span>
          <div>
            <button aria-pressed={!f.sub} onClick={() => update({ sub: "" })}>全部</button>
            {[...subs].map(([id, label]) => <button key={id} aria-pressed={id === f.sub}
              title={label + " · " + subCounts.get(id) + " 件"} onClick={() => update({ sub: f.sub === id ? "" : id })}>
              {label}<small>{subCounts.get(id)}</small>
            </button>)}
          </div>
        </div>}
        {withJob && <div className="ci-filter">
          <span>{equipment ? "等级" : "职业"}</span>
          <div>
            {equipment && <>
              <div className="ci-level">{levelInput("min", "最低等级")}<i>–</i>{levelInput("max", "最高等级")}</div>
              {["85", "90"].map(lv => {
                const on = f.min === lv && f.max === lv;
                return <button key={lv} aria-pressed={on}
                  onClick={() => update({ min: on ? "" : lv, max: on ? "" : lv })}>Lv.{lv}</button>;
              })}
              <span className="ci-job-label">职业</span>
            </>}
            <select aria-label="适用职业" value={f.match ? recipient?.jobCode ?? "" : f.job}
              onChange={e => update({ job: e.target.value, match: false })}>
              <option value="">不限职业</option><option value="shared">仅全职业通用</option>
              {jobNames.map((name, i) => <option key={name} value={i}>{name}</option>)}
            </select>
            <button className="ci-switch" role="switch" aria-checked={f.match}
              title="仅看当前选中角色职业可用的物品" onClick={() => {
                if (!recipient && !f.match) return chooseCharacter(() => update({ match: true }));
                update({ match: !f.match });
              }}><i />仅看当前角色职业</button>
          </div>
        </div>}
        <div className="ci-filter-pair">
          <div className="ci-filter">
            <span>品级</span>
            <div>
              <button aria-pressed={!f.grades.length} onClick={() => update({ grades: [] })}>全部</button>
              <button aria-pressed={f.grades.includes(-1)} onClick={() => update({ grades: toggle(f.grades, -1) })}>未标注</button>
              {itemRarities.map((name, id) => <button key={name} aria-pressed={f.grades.includes(id)}
                onClick={() => update({ grades: toggle(f.grades, id) })}>
                <i className="ci-dot" style={{ background: "var(--grade-" + id + ")" }} />{name}
              </button>)}
            </div>
          </div>
          <div className="ci-filter" role="group" aria-label="堆叠">
            <span>堆叠</span>
            <div>
              {stackOptions.map(([stack, label]) => <button key={stack} aria-pressed={f.stack === stack}
                onClick={() => update({ stack })}>{label}</button>)}
            </div>
          </div>
        </div>
        <div className="ci-filter">
          <span>绑定</span>
          <div>
            <button aria-pressed={!f.bindings.length} onClick={() => update({ bindings: [] })}>全部</button>
            {Object.entries(bindings).map(([id, label]) => <button key={id} aria-pressed={f.bindings.includes(id)}
              onClick={() => update({ bindings: toggle(f.bindings, id) })}>{label}</button>)}
          </div>
        </div>
      </div>}
      <div className="ci-sort">
        <span className="ci-count" aria-live="polite">{active.label} · <b>{total}</b> 件</span>
        <select aria-label="排序方式" value={order} onChange={e => { setOrder(e.target.value as Order); setPage(0); }}>
          <option value="mix">综合排序</option>
          <option value="level">等级从高到低</option><option value="grade">品级编号降序</option><option value="id">ID 从小到大</option>
        </select>
        <button className="ci-switch" role="switch" aria-checked={f.hideExpired}
          onClick={() => update({ hideExpired: !f.hideExpired })}><i />排除已过期</button>
        <button className="ci-reset" onClick={reset}><RotateCcw size={13} />重置筛选</button>
      </div>
      {!grid && <div className="ci-columns ci-labels" aria-hidden="true">
        <span>物品名称 / ID</span><span>类型 / 等级</span><span>绑定 / 有效期</span>
        <span>数量</span><span>操作</span>
      </div>}
      <div ref={scroll} className={"ci-results" + (grid ? " is-grid" : "")}>
        {error && <div role="alert">{error} <button onClick={() => setRetry(v => v+1)}>重试</button></div>}
        {loading && <div className="ci-empty" role="status">正在读取目录…</div>}
        {!loading && !error && !items.length && <div className="ci-empty">
          <SearchX size={32} />
          <h3>{invalidLevel ? "最低等级不能高于最高等级" : "没有符合条件的物品"}</h3>
          <button className="secondary" onClick={reset}>清除筛选条件</button>
        </div>}
        {items.map(item => {
          const { id, name } = item;
          const saved = shortcuts?.favorites.includes(id);
          const count = qty[id] ?? 1;
          const line = { item, count };
          const multiple = slotCount(line) > 1;
          const wearable = item.primaryCategory === "equipment" || item.primaryCategory === "avatar";
          const meta = wearable ? jobs(item) : item.level > 0 ? "使用等级 Lv." + item.level : "不限等级";
          const shortMeta = wearable && item.usableJobs.length > 1
            ? item.usableJobs[0] + " 等 " + item.usableJobs.length + " 职业" : meta;
          return <article key={id} className="ci-columns ci-row" data-item={id} style={grade(item)}>
            <div className="ci-product">
              {favorite && <button className="ci-star" aria-label={"收藏 " + name} title={saved ? "取消收藏" : "添加收藏"}
                aria-pressed={saved} onClick={() => favorite(id)}>
                <Star size={15} fill={saved ? "currentColor" : "none"} />
              </button>}
              <ItemTrigger item={item}>
                <span><strong>{name}</strong><small><b>{itemRarities[item.rarity] ?? "未标注"}</b>#{id}</small></span>
              </ItemTrigger>
            </div>
            <div className="ci-meta" title={meta}>
              {item.subCategoryLabel}{wearable && item.level > 0 && <span> Lv.{item.level}</span>}<small>{shortMeta}</small>
            </div>
            <div className="ci-validity"><Binding item={item} /><small className={item.expired ? "expired" : ""}>{duration(item)}</small></div>
            <div className="ci-amount">
              <Quantity name={name} value={count} set={value => setQty(prev => ({ ...prev, [id]: value }))} />
              {!multiple && <small>{stackLabel(item.stackLimit)}</small>}
            </div>
            <div className="ci-actions">
              {inspect && <button className="ci-action-wide" onClick={() => inspect(String(id))}>详情</button>}
              {mode !== "mail" ? <button className="ci-add" disabled={!writable || item.invalid} onClick={() => add(line)}>
                {mode === "library" ? "去发邮件" : "选用"}
              </button> : <>
              <button disabled={!writable || item.invalid} className="ci-add" aria-label={"加入待发篮 " + name} title="加入待发篮" onClick={() => add(line)}>
                <Plus size={15} />添加
              </button>
              <button disabled={!writable || item.invalid} className="ci-quick" aria-label={"快发 " + name} title="快发" onClick={() => quick?.(line)}>
                <Zap size={14} /><span>快发</span>
              </button></>}
            </div>
            {multiple && <p className="ci-usage" role="status">{slotUsage(line)}</p>}
          </article>;
        })}
      </div>
      <div className="ci-pager">
        <span>{items.length ? first + 1 : 0}–{Math.min(first + pageSize, total)} / {total} 件物品</span>
        <button disabled={!current} aria-label="上一页" onClick={() => setPage(current - 1)}><ChevronLeft size={15} /></button>
        {Array.from({ length: Math.min(5, pages) }, (_, j) => Math.max(0, Math.min(pages - 5, current - 2)) + j).map(i => <button key={i} aria-current={i === current ? "page" : undefined}
          onClick={() => setPage(i)}>{i + 1}</button>)}
        <button disabled={current + 1 >= pages} aria-label="下一页" onClick={() => setPage(current + 1)}><ChevronRight size={15} /></button>
      </div>
    </section>;
}
