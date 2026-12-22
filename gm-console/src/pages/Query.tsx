import { attributeNames } from "../catalog/model";
import { useEffect, useState } from "react";
import { useLive } from "../api/context";
import { UnifiedItemCatalog } from "../catalog/UnifiedItemCatalog";
import { ItemIcon } from "../catalog/ItemIcon";
import { Players } from "./Players";
import { Tabs, Modal, type PageProps } from "../ui";

export function QueryPage(props: PageProps) {
  const live = useLive();
  const [tab, setTab] = useState<"players" | "items">("players");
  return (
    <>
      {live && (
        <div className="section-tabs">
          <Tabs
            label="查询范围"
            items={[
              { id: "players", label: "账号与角色" },
              { id: "items", label: "PVF 物品库" },
            ]}
            value={tab}
            onChange={(value) => {
              live?.navigate("query", true);
              setTab(value);
            }}
          />
        </div>
      )}
      {tab === "players" ? (
        <Players {...props} />
      ) : (
        <ItemLibrary {...props} />
      )}
    </>
  );
}
export function ItemLibrary({ state, character, composeItem, chooseCatalogCharacter, compact, toggleDensity }: PageProps) {
  const live = useLive();
  const [focus, setFocus] = useState("");
  const detail = state.api?.resources.libraryItem;
  useEffect(() => {
    if (!focus || !live) return;
    void live.guard(() => live.libraryItem(focus));
    return () => live.cancelScope("libraryItem");
  }, [live, focus]);
  return (
    <>
      <div className="ci-workspace standalone">
        <UnifiedItemCatalog mode="library" recipient={character.id ? character : undefined}
          compact={compact} toggleDensity={toggleDensity} chooseCharacter={after => chooseCatalogCharacter?.(after)}
          writable={!!state.api?.features["mail.write"] && !!composeItem} inspect={setFocus}
          add={line => composeItem?.(line)} />
      </div>
      {focus && detail?.id === focus && (
        <Modal title="PVF 物品详情" onClose={() => setFocus("")}>
          <h3><ItemIcon id={focus} />{detail.item?.name || `物品 ${focus}`}</h3>
          {detail.loading ? (
            <p role="status">正在读取物品详情</p>
          ) : (
            <>
              {(detail.texts || []).map((v: any, i: number) => (
                <div key={i}>
                  <h4>{v.title}</h4>
                  <p style={{ whiteSpace: "pre-wrap" }}>{v.text}</p>
                </div>
              ))}
              {(detail.attributes || []).map((v: any, i: number) => (
                <p key={i}>
                  {v.label || attributeNames[v.name] || v.name}：
                  {v.display ?? v.value ?? (v.values || []).join(" / ")}
                </p>
              ))}
              <details>
                <summary>物品属性与条件</summary>
                <Sections rows={detail.sections || []} />
              </details>
              <small className="muted">PVF {detail.pvfChecksum}</small>
            </>
          )}
        </Modal>
      )}
    </>
  );
}
function Sections({ rows }: { rows: any[] }) {
  return (
    <div>
      {rows.map((v, i) => (
        <div key={i}>
          <strong>{v.label || v.name}</strong>
          <p style={{ whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>
            {(v.values || []).join(" · ")}
          </p>
          {v.children?.length > 0 && <Sections rows={v.children} />}
        </div>
      ))}
    </div>
  );
}
