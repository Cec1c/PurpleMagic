import { prepareMail, scheduleMail } from "./mail";
import { activityChanges, type ActivitySnapshot } from "../activities";
import { executeActivitySave, publishActivities } from "./activities";
import { itemExpirationLabel } from "../item-expiration";
import type { Command, Selection } from "../domain";
import { benefitReward, computeCeraAdjustment } from "../domain";
import type { ConsoleAPI } from "./console";
import type { DTO, Pending, Step } from "./model";
import { segment, ApiError, safeNumber } from "./http";
const reason = "PurpleMagic 管理操作";
type BalanceOperation = "gold" | "currency";
function balanceOperation(path: string): BalanceOperation | undefined {
  if (path.endsWith("/gold-operations")) return "gold";
  if (path.endsWith("/currency-adjustments")) return "currency";
  return undefined;
}
function balanceAccountId(path: string, body: DTO): string | undefined {
  if (body?.accountId) return String(body.accountId);
  const match = path.match(/\/accounts\/([^/]+)\/currency-adjustments$/);
  if (!match) return undefined;
  try {
    return decodeURIComponent(match[1]);
  } catch {
    return match[1];
  }
}
function balanceSnapshot(api: ConsoleAPI, kind: BalanceOperation, accountId?: string): string | undefined {
  if (kind === "gold") return api.meta.resources.gold?.balance == null ? undefined : String(api.meta.resources.gold.balance);
  const panel = accountId && api.meta.accountPanel?.accountId === accountId ? api.meta.accountPanel.currency : undefined;
  const value = panel?.balance ?? (api.meta.resources.currency?.accountId === accountId || !accountId ? api.meta.resources.currency?.balance : undefined);
  return value == null ? undefined : String(value);
}
function balanceRevision(api: ConsoleAPI, kind: BalanceOperation, accountId?: string): string | undefined {
  if (kind === "gold") return api.meta.resources.gold?.revision;
  const panel = accountId && api.meta.accountPanel?.accountId === accountId ? api.meta.accountPanel.currency : undefined;
  return panel?.revision || (api.meta.resources.currency?.accountId === accountId || !accountId ? api.meta.resources.currency?.revision : undefined);
}
function revisionConflictWithChangedBalance() {
  return new ApiError("余额已变化，已刷新最新余额，请核对后重新提交", 409, "revision_conflict");
}
async function refreshRevisionConflict(api: ConsoleAPI, path: string, accountId: string | undefined, before: string | undefined) {
  const kind = balanceOperation(path);
  if (!kind) return false;
  await api.balances([kind], kind === "currency" ? accountId : undefined);
  const after = balanceSnapshot(api, kind, accountId);
  if (before === undefined || after === undefined || after !== before) throw revisionConflictWithChangedBalance();
  return true;
}
function changed(a: unknown, b: unknown) {
  return !(Object.is(a, b) || (Number.isNaN(a) && Number.isNaN(b)));
}
function integer(n: number, min = 0, max = 2147483647) {
  if (!Number.isSafeInteger(n) || n < min || n > max)
    throw new Error(`请输入 ${min}–${max} 之间的整数`);
}
export async function prepareOperation(
  api: ConsoleAPI,
  command: Command,
  selection: Selection,
): Promise<Pending> {
  const id = crypto.randomUUID();
  const c = api.state.characters.find((c) => c.id === api.current);
  const base = c ? `/api/v1/characters/${segment(c.id)}` : "";
  const p: Pending = {
    id,
    createdAt: new Date().toISOString(),
    title: "确认本次修改",
    target: c?.name || "系统配置",
    summary: "",
    steps: [],
    confirmed: false,
  };
  const add = (
    label: string,
    path: string,
    body: DTO,
    extra: Partial<Step> = {},
  ) => {
    const step = { id: `${id}-${p.steps.length}`, label, path, body, ...extra };
    p.steps.push(step);
    return step;
  };
  const preview = async (
    label: string,
    path: string,
    body: DTO,
    refreshRead?: string,
  ) => {
    const kind = balanceOperation(path);
    const targetAccountId = kind ? balanceAccountId(path, body) : undefined;
    const before = kind ? balanceSnapshot(api, kind, targetAccountId) : undefined;
    let data: DTO;
    for (let attempt = 0; ; attempt++) {
      try {
        data = await api.http.post(path + "/preview", body);
        break;
      } catch (e) {
        if (!(e instanceof ApiError && e.status === 409 && e.code === "revision_conflict" && kind && attempt === 0)) throw e;
        await refreshRevisionConflict(api, path, targetAccountId, before);
        const revision = balanceRevision(api, kind, targetAccountId);
        if (!revision) throw revisionConflictWithChangedBalance();
        body = { ...body, revision };
      }
    }
    if (path.endsWith("/inventory-operations")) p.inventoryForceAvailable = data.forceAvailable === true;
    return add(
      label,
      path,
      {
        ...body,
        ...(data.planToken ? { planToken: data.planToken } : {}),
        ...(data.definitionRevision
          ? { definitionRevision: data.definitionRevision }
          : {}),
        ...(data.items ? { items: data.items } : {}),
        ...(!data.receipt && data.revision ? { revision: data.revision } : {}),
        ...(data.pvfChecksum ? { pvfChecksum: data.pvfChecksum } : {}),
      },
      { result: data.receipt || data, refreshRead },
    );
  };
  if (command.kind === "item" || command.kind === "delete-items" || command.kind === "replace-item") {
    if (!c) throw new Error("请先选择角色");
    const keys = command.kind === "delete-items" ? command.keys : [command.key];
    if (!keys.length) throw new Error("请先选择物品");
    const selected = [];
    const labels: string[] = [];
    const scopes = new Set<string>();
    let checksum = "";
    let options: DTO = {};
    const details = await Promise.all(keys.map(async key => {
      const item = api.state.items.find((i) => i.key === key);
      if (!item?.remote) throw new Error("物品列表已变更，请重新选择");
      const o = item.remote.options || (await api.http.fresh(
        `${base}/inventory/${segment(item.remote.container)}/${item.slot}/options`,
      )).data;
      return {item, o};
    }));
    for (const {item, o} of details) {
      if (!item.remote) throw new Error("物品列表已变更，请重新选择");
      labels.push(`${item.name}（${item.remote!.container} / ${item.slot}）`);
      const v = o.item;
      if (String(v.itemId) !== item.id || Number(v.count) !== item.count || v.bound !== item.bound)
        throw new Error("物品已变更，请刷新详情后重试");
      if (item.remote.revision && item.remote.revision !== v.revision)
        throw new Error("物品已变更，请刷新详情后重试");
      if (checksum && checksum !== v.pvfChecksum)
        throw new Error("PVF 已变更，请刷新");
      checksum = v.pvfChecksum;
      scopes.add(o.ownerScope);
      if (command.kind === "delete-items" && !o.canDelete)
        throw new Error(`${item.name} 暂不支持删除`);
      selected.push({
        container: item.remote.container,
        slot: item.slot,
        revision: v.revision,
        ...(v.relatedRevision ? { relatedRevision: v.relatedRevision } : {}),
      });
      if (command.kind === "replace-item") {
        if (!o.canReplace) throw new Error("此物品不支持 ID 替换");
        if (command.version !== item.version) throw new Error("详情已刷新，请核对后再替换");
        if (!/^[1-9][0-9]*$/.test(command.itemId)) throw new Error("请输入有效的物品 ID");
        integer(Number(command.itemId), 1, 4294967295);
        options.itemId = command.itemId;
        p.summary = `${labels[0]}：ID ${item.id} → ${command.itemId}；保留数量、绑定、期限和实例属性`;
      }
      if (command.kind === "item") {
        if (command.version !== item.version)
          throw new Error("详情已刷新，请核对修改后再保存");
        const d = command.patch,
          e = o.configuration?.equipment;
        if (changed(d.bound, item.bound))
          throw new Error("当前物品的绑定状态由游戏规则维护");
        if (changed(d.count, item.count)) {
          integer(
            d.count,
            Number(o.quantity?.min ?? 1),
            Number(o.quantity?.max ?? 0),
          );
          if (!o.quantity) throw new Error("此物品数量固定");
          options.count = String(d.count);
        }
        if (changed(d.enhance, item.enhance)) {
          if (!e?.canUpgrade) throw new Error("此物品不支持强化");
          integer(d.enhance, 0, e.maxUpgradeLevel);
          options.upgradeLevel = d.enhance;
        }
        if (changed(d.amplify, item.amplify)) {
          if (!e?.canAmplify) throw new Error("此物品不支持增幅");
          integer(d.amplify, 0, 4);
          options.amplifyType = d.amplify;
        }
        if (changed(d.forge, item.forge)) {
          if (!e?.canForge) throw new Error("此物品不支持锻造");
          integer(d.forge, 0, e.maxForgingLevel);
          options.forgingLevel = d.forge;
        }
        if (command.expirationDays !== undefined) {
          const expiration = o.configuration?.expiration;
          if (!expiration?.canOverride)
            throw new Error("此物品没有可调整的期限");
          integer(command.expirationDays, 1, expiration.maxDays);
          options.expirationDays = command.expirationDays;
        }
        const changes = [
          options.count !== undefined
            ? `数量 ${item.count} → ${options.count}`
            : "",
          options.upgradeLevel !== undefined
            ? `强化 ${item.enhance} → ${options.upgradeLevel}`
            : "",
          options.amplifyType !== undefined
            ? `增幅属性 → ${e.amplifyTypes.find((x: DTO) => x.value === options.amplifyType)?.label}`
            : "",
          options.forgingLevel !== undefined
            ? `锻造 ${item.forge} → ${options.forgingLevel}`
            : "",
          options.expirationDays !== undefined
            ? `有效期重设为 ${options.expirationDays} 天`
            : "",
        ].filter(Boolean);
        p.summary = `${labels[0]}：${changes.join("；")}`;
        if (!Object.keys(options).length) throw new Error("没有需要保存的修改");
      }
    }
    if (scopes.size !== 1) throw new Error("请分别处理角色物品和账号共享资产");
    if (command.kind === "delete-items")
      p.summary = `删除 ${labels.length} 件物品：${labels.join("、")}`;
    await preview(p.summary, base + "/inventory-operations", {
      accountId: c.accountId,
      action: command.kind === "delete-items" ? "delete" : "configure",
      items: selected,
      ...(command.kind !== "delete-items" ? { options } : {}),
      pvfChecksum: checksum,
      reason,
    });
  } else if (command.kind === "mail") {
    integer(command.gold);
    await prepareMail(api, command, selection, p);
  } else if (command.kind === "delete-mail") {
    if (!c) throw new Error("请先选择角色");
    p.summary = `删除 ${command.ids.length} 封邮件及其中未领取的附件和金币：${command.ids.map((id) => api.state.mails.find((m) => m.id === id)?.title || id).join("、")}`;
    await preview(p.summary, base + "/mailbox-operations", {
      accountId: c.accountId,
      items: command.ids.map((mailId) => ({ mailId, revision: "" })),
      discardUnclaimed: true,
      reason,
    });
  } else if (command.kind === "quest") {
    if (!command.selectedTargets && (!c || command.characterId !== c.id))
      throw new Error("角色已切换，请重新选择任务");
    const recipients = command.selectedTargets ? await api.resolveSelection(selection) : [c!];
    if (!recipients.length || recipients.length > 100) throw new Error("请选择 1–100 个角色");
    if (!command.ids.length || command.ids.length > 100) throw new Error("请选择 1–100 个任务");
    p.recipients = recipients.map(({id, name, accountId}) => ({id, name, accountId}));
    p.target = `${recipients.length} 个角色`;

    const action = command.status === "completed" ? "complete" : "reset";
    p.summary =
      action === "complete"
        ? "完成选中任务并同步开槽（不发金币、经验和道具）"
        : "恢复选中任务为未完成";
    p.summary += `：${command.ids.map((id) => api.meta.quests.find((q) => q.id === id)?.name || id).join("、")}`;
    for (const target of recipients) await preview(`${target.name}：${p.summary}`, `/api/v1/characters/${segment(target.id)}/quest-operations`, {
      accountId: target.accountId,
      action,
      questIds: command.ids,
      revision: "",
      pvfChecksum: api.meta.questPVF,
      reason,
    });
  } else if (command.kind === "premium-grant") {
    integer(command.days, 1, 3650);
    if (!command.accountId?.trim()) throw new Error("请先选择账号");
    if (!command.standalone && (!c || c.accountId !== command.accountId)) throw new Error("账号已切换，请重新选择");
    if (!api.meta.features["premium.write"]) throw new Error("当前网关尚未开放黑钻开通");
    p.title = "确认黑钻续期";
    const panelAcc = api.meta.accountPanel?.accountId === command.accountId ? api.meta.accountPanel.account : undefined;
    p.target = panelAcc?.name || api.state.accounts.find(a => a.id === command.accountId)?.name || command.accountId;
    p.summary = `为该账号开通 / 续期黑钻贵族 ${command.days} 天，账号内所有角色共享`;
    add(p.summary, `/api/v1/accounts/${segment(command.accountId)}/premium-grants`, {days:command.days});
  } else if (command.kind === "rename-character") {
    if (!c || command.characterId !== c.id) throw new Error("角色已切换，请重新填写名字");
    if (!api.meta.features["characters.rename"]) throw new Error("当前服务未启用角色改名");
    if (c.name !== command.expectedName) throw new Error("角色名已变化，请刷新后重试");
    const newName = command.newName.trim();
    if (!newName || newName === c.name) throw new Error("请输入与当前名字不同的新角色名");
    p.title = "确认角色改名";
    p.summary = `角色 ID ${c.id}：${c.name} → ${newName}`;
    await preview(p.summary, base + "/rename-operations", {
      accountId: c.accountId, expectedName: command.expectedName, newName, reason,
    });
  } else if (command.kind === "rename-adventure") {
    if (!command.accountId?.trim()) throw new Error("请先选择账号");
    if (!command.standalone && (!c || command.accountId !== c.accountId)) throw new Error("账号已切换，请重新填写冒险团名");
    if (!api.meta.features["adventure.rename"]) throw new Error("当前服务未启用冒险团改名");
    const current = command.standalone
      ? (api.meta.accountPanel?.accountId === command.accountId ? api.meta.accountPanel.adventureName : api.meta.resources.adventureName)
      : api.meta.resources.adventureName;
    if (!current || current.accountId !== command.accountId || current.name !== command.expectedName) throw new Error("冒险团名已变化，请刷新后重试");
    const newName = command.newName.trim();
    if (!newName || newName === current.name) throw new Error("请输入与当前名字不同的新冒险团名");
    p.title = "确认冒险团改名";
    const panelAcc = api.meta.accountPanel?.accountId === command.accountId ? api.meta.accountPanel.account : undefined;
    p.target = panelAcc?.name || api.state.accounts.find(a => a.id === command.accountId)?.name || command.accountId;
    p.summary = `账号 ${command.accountId} 的冒险团：${current.name} → ${newName}`;
    await preview(p.summary, `/api/v1/accounts/${segment(command.accountId)}/adventure-rename-operations`, {
      expectedName: command.expectedName, newName, reason,
    });
  } else if (command.kind === "reset-dungeon-quota") {
    if (!c || command.characterId !== c.id) throw new Error("角色已切换，请重新选择");
    if (!api.meta.features["dungeonQuotas.write"]) throw new Error("当前服务尚未开放副本额度重置");
    const runQuotaPreview = async (data: DTO) => {
      if (api.current === c.id) {
        api.meta.resources.dungeonQuotas = data;
        api.publish();
      }
      const entry = (data?.quotas || []).find((q: DTO) => q.key === command.quotaKey);
      if (!entry) throw new Error("请选择有效的副本额度重置项");
      if (!entry.canReset || !(entry.used > 0)) throw new Error("当前副本未消耗次数，无需重置");
      p.title = "确认重置副本额度";
      p.summary = `重置「${entry.name}」已用次数：${entry.used}/${entry.limit} → 0/${entry.limit}（切换频道或重新选择角色后刷新客户端次数显示）`;
      await preview(p.summary, base + "/dungeon-quota-operations", {
        accountId: c.accountId,
        action: "reset",
        quotaKey: command.quotaKey,
        revision: data.revision,
        pvfChecksum: data.pvfChecksum,
        definitionRevision: data.definitionRevision || "",
        reason,
      });
    };
    const { data: initial } = await api.http.fresh(`${base}/dungeon-quotas`);
    try {
      await runQuotaPreview(initial);
    } catch (e) {
      if (!(e instanceof ApiError && e.status === 409 && ["revision_conflict", "pvf_conflict", "plan_conflict"].includes(e.code))) throw e;
      const { data: freshData } = await api.http.fresh(`${base}/dungeon-quotas`);
      await runQuotaPreview(freshData);
    }
  } else if (command.kind === "reset-skill-points") {
    if (!c || command.characterId !== c.id) throw new Error("角色已切换");
    const { data } = await api.http.fresh(base + "/skill-points");
    p.summary = `按 Lv.${data.level} 恢复 SP / TP 总量为 ${data.definition.sp} / ${data.definition.tp}，清除额外点数，保留已学技能和已用点数`;
    await preview(p.summary, base + "/skill-point-operations", {
      accountId: c.accountId, action: "reset_defaults", target: "both", amount: "0",
      revision: data.revision, definitionRevision: data.definitionRevision, reason,
    });
  } else if (command.kind === "growth") {
    if (!c || command.characterId !== c.id) throw new Error("角色已切换");
    integer(command.level, 1, api.meta.maxLevel ?? 90);
    integer(command.sp, 0, 65535);
    integer(command.tp, 0, 65535);
    const r = api.meta.resources;
    const job = api.meta.jobs.find(
      (j) => j.value === command.job || j.label === command.job,
    );
    p.summary = `等级 ${command.level} · ${job?.label || command.job} · 额外 SP ${command.sp} / TP ${command.tp}`;
    if (command.level !== c.level) {
      if (!r.level) throw new Error("等级数据尚未读取");
      await preview(`等级 → ${command.level}`, base + "/level-operations", {
        accountId: c.accountId,
        targetLevel: command.level,
        revision: r.level.revision,
        pvfChecksum: r.level.definition.pvfChecksum,
        definitionRevision: "",
        reason,
      });
    }
    if (
      job &&
      job.value !==
        `${r.profession?.balance.job}:${r.profession?.balance.growType}`
    ) {
      const [targetJob, targetGrowType] = job.value.split(":").map(Number);
      await preview(
        `职业 → ${job.label}`,
        base + "/profession-operations",
        {
          accountId: c.accountId,
          targetJob,
          targetGrowType,
          revision: r.profession.revision,
          pvfChecksum: r.profession.pvfChecksum,
          definitionRevision: "",
          reason,
        },
        p.steps.length ? base + "/profession" : undefined,
      );
    }
    for (const [target, value, old] of [
      ["sp", command.sp, c.sp],
      ["tp", command.tp, c.tp],
    ] as const) {
      if (value === old) continue;
      if (!r.skillPoints) throw new Error("技能点数据尚未读取");
      await preview(
        `额外 ${target.toUpperCase()} → ${value}`,
        base + "/skill-point-operations",
        {
          accountId: c.accountId,
          action: "set",
          target,
          amount: String(value),
          revision: r.skillPoints.revision,
          definitionRevision: r.skillPoints.definitionRevision,
          reason,
        },
        p.steps.length ? base + "/skill-points" : undefined,
      );
    }
  } else if (command.kind === "character-gold") {
    if (!c || command.characterId !== c.id) throw new Error("角色已切换，请重新选择");
    if (!api.meta.features["gold.write"]) throw new Error("当前服务未开放角色金币修改");
    const r = api.meta.resources;
    if (!r.gold?.revision) throw new Error("角色金币尚未读取完成");
    integer(command.gold);
    if (!changed(command.gold, c.gold)) throw new Error("没有需要保存的修改");
    p.title = "确认修改金币";
    await preview(
      `金币 → ${command.gold.toLocaleString()}`,
      base + "/gold-operations",
      {
        accountId: c.accountId,
        action: "set",
        amount: String(command.gold),
        revision: r.gold.revision,
        reason,
      },
    );
    p.summary = p.steps.map((s) => s.label).join("；");
  } else if (command.kind === "account-currency") {
    if (!command.accountId?.trim()) throw new Error("请先选择账号");
    if (!command.standalone && (!c || c.accountId !== command.accountId)) throw new Error("账号已切换，请重新选择");
    if (!api.meta.features["currency.write"]) throw new Error("当前服务未开放账号点券调整");
    const wallet = command.standalone
      ? (api.meta.accountPanel?.accountId === command.accountId ? api.meta.accountPanel.currency : api.meta.resources.currency)
      : api.meta.resources.currency;
    if (!wallet?.revision || (wallet.accountId && wallet.accountId !== command.accountId)) {
      throw new Error("点券余额尚未读取，请刷新后重试");
    }
    const calc = computeCeraAdjustment(String(wallet.balance ?? "0"), command.mode, command.amountText);
    if (!calc.valid) throw new Error(calc.error || "请输入有效的点券整数金额");
    p.title = "确认调整点券";
    const panelAcc = api.meta.accountPanel?.accountId === command.accountId ? api.meta.accountPanel.account : undefined;
    p.target = panelAcc?.name || api.state.accounts.find(a => a.id === command.accountId)?.name || command.accountId;
    const sign = calc.delta > 0n ? "+" : "";
    const label = `点券 ${calc.current.toLocaleString()} → ${calc.after.toLocaleString()}（${sign}${calc.delta.toLocaleString()}）`;
    add(
      label,
      `/api/v1/accounts/${segment(command.accountId)}/currency-adjustments`,
      { currency: "cera", amount: calc.delta.toString(), revision: wallet.revision, reason },
    );
    p.summary = label;
  } else if (command.kind === "currency") {
    if (!c || command.characterId !== c.id) throw new Error("角色已切换");
    const a = api.state.accounts.find((a) => a.id === c.accountId)!;
    const r = api.meta.resources;
    if (changed(command.tokens, a.tokens))
      throw new Error("代币券暂无管理写入契约");
    if (changed(command.gold, c.gold)) {
      integer(command.gold);
      await preview(
        `金币 → ${command.gold.toLocaleString()}`,
        base + "/gold-operations",
        {
          accountId: c.accountId,
          action: "set",
          amount: String(command.gold),
          revision: r.gold.revision,
          reason,
        },
      );
    }
    const pointsText = command.pointsText ?? (Number.isFinite(command.points) ? String(command.points) : "");
    if (
      pointsText !== a.rawPoints &&
      (command.pointsText !== undefined || changed(command.points, a.points))
    ) {
      if (
        !/^\d+$/.test(pointsText) ||
        BigInt(pointsText) > 9223372036854775807n
      )
        throw new Error("请输入有效的点券整数金额");
      const amount = (
        BigInt(pointsText) - BigInt(r.currency.balance)
      ).toString();
      add(
        `点券 → ${BigInt(pointsText).toLocaleString()}`,
        `/api/v1/accounts/${segment(c.accountId)}/currency-adjustments`,
        { currency: "cera", amount, revision: r.currency.revision, reason },
      );
    }
    p.summary = p.steps.map((s) => s.label).join("；");
  } else if (command.kind === "activity-save") {
    if (!api.meta.features["activities.write"]) throw new Error("当前服务尚未开放活动配置保存");
    const { data } = await api.http.fresh<ActivitySnapshot>("/api/v1/activities");
    publishActivities(api, data);
    if (data.revision !== command.revision) throw new ApiError("活动配置已更新，请按当前状态重新选择", 409, "revision_conflict");
    const changes = activityChanges(data, command.activities);
    p.title = "确认活动配置";
    p.target = "全服游戏活动";
    p.summary = `保存 ${changes.length} 个活动开关，游戏服务下次重启时生效。`;
    p.activityChanges = changes;
    add("保存活动配置", "/api/v1/activities", {
      revision: data.revision,
      activities: changes.map(({ id, enabled }) => ({ id, enabled })),
    }, { kind: "activities" });
  } else if (command.kind === "benefit-create") {
    const reward = benefitReward(command);
    let itemFields: DTO = {};
    if (reward.item) {
      const { data } = await api.http.fresh(`/api/v1/items/${segment(reward.item.id)}/grant-options`);
      if (data.kind === "equipment" && reward.item.count !== 1)
        throw new Error("装备每封邮件数量为 1");
      reward.summary = `${data.name}（${reward.item.id}）× ${reward.item.count.toLocaleString()}`;
      itemFields = { itemId: reward.item.id, count: reward.item.count, pvfChecksum: data.pvfChecksum,
        options: { reinforce: 0, amplifyType: 0, forgingLevel: 0, expireDays: 0, equipmentQuality: "default" } };
    }
    p.target =
      "全部现有角色" + (command.scope === "future" ? "及未来角色" : "") +
      (reward.grantScope === "account" ? "，同账号仅发一次" : "");
    p.summary = `${command.name} · ${reward.grantScope === "account" ? "每账号一次" : "每角色一次"} · ${reward.summary}${reward.cera ? " · 直接存入账号" : ""}${command.enabled ? " · 创建后立即启用" : ""}`;
    add("创建福利规则", "/api/v1/benefits", {
      title: command.name,
      body: command.name,
      gold: reward.gold,
      ...(reward.cera ? { cera: reward.cera } : {}),
      ...itemFields,
      scope: reward.grantScope,
      autoNewCharacters: command.scope === "future",
    });
    if (command.enabled)
      add(
        "启用自动发放",
        "",
        { confirm: true, enabled: true },
        { kind: "benefit-enable" },
      );
  } else if (command.kind === "benefit-redeliver") {
    if (!api.meta.features.backgroundBenefits) throw new Error("补发服务尚未就绪，请刷新页面后重试");
    const path = `/api/v1/benefits/${segment(command.id)}`;
    const { data: rule } = await api.http.fresh(path);
    if (!rule.enabled) throw new Error("请先启用福利规则再补发");
    p.title = "确认补发未收到的福利";
    p.target = rule.reward.title;
    p.summary = `按原规则检查本次开始前已创建的${rule.scope === "account" ? "账号及其收件角色" : "角色"}，补发符合条件且尚未收到的奖励。已领取记录保持，${rule.scope === "account" ? "每账号" : "每角色"}仅发一次。任务在后台继续，进度可在发放详情查看。`;
    add("开始后台补发", path + "/redelivery", { revision: rule.revision, confirm: true });
  } else if (command.kind === "benefit-delete") {
    if (!api.meta.features["benefits.delete"]) throw new Error("删除功能尚未就绪，请刷新后重试");
    const path = `/api/v1/benefits/${segment(command.id)}`;
    const {data: rule} = await api.http.fresh(path);
    p.title = "删除福利规则";
    p.target = rule.reward.title;
    p.summary = "删除后停止后续发放，并从规则列表移除。已发放的奖励和领取记录保留。";
    add("删除福利规则", path + "/delete", {revision: rule.revision, confirm: true});
  } else if (command.kind === "benefit-toggle") {
    const b = api.state.benefits.find((b) => b.id === command.id);
    if (!b) throw new Error("规则不存在");
    p.target = b.name;
    p.summary = b.enabled ? "暂停自动发放" : "启用后自动发放";
    add(p.summary, `/api/v1/benefits/${segment(b.id)}/state`, {
      revision: b.revision,
      enabled: !b.enabled,
      confirm: true,
    });
  } else if (command.kind === "task-control") {
    const path = `/api/v1/tasks/${segment(command.id)}`;
    const { data: task } = await api.http.fresh(path);
    p.target = task.reward.title;
    p.summary =
      command.action === "pause"
        ? "暂停后续批次"
        : command.action === "retry"
          ? `重试 ${task.failed} 个失败收件人`
          : `继续发放 ${task.pending} 个收件人`;
    if (command.action === "pause") {
      if (!api.meta.features.backgroundMail)
        throw new Error("当前服务按本次操作连续发放");
      add(p.summary, path + "/pause", {
        revision: task.revision,
        confirm: true,
      });
    } else
      add(
        p.summary,
        path + "/run",
        {
          revision: task.revision,
          confirm: true,
          retry: command.action === "retry",
        },
        { kind: "task", result: task },
      );
  } else if (command.kind === "news" || command.kind === "news-delete" || command.kind === "news-move") {
    const hub = api.meta.hub;
    if (!hub) throw new Error("公告与下载源尚未载入，请重试");
    const selected = api.state.news.find(n => n.id === command.id);
    const draft = selected && !selected.published ? selected : undefined;
    const originId = draft?.originId ?? (command.id.startsWith("draft-") ? "" : command.id);
    const revision = command.sourceRevision || draft?.sourceRevision || selected?.sourceRevision || hub.newsRevision;
    p.target = command.kind === "news" ? command.title : selected?.title || "公告";
    if (command.kind === "news-delete" && draft) {
      p.summary = "删除本地公告草稿";
      add("删除草稿", "local-news-delete", {id: draft.id});
    } else if (command.kind === "news" && !command.published) {
      p.summary = "保存公告草稿";
      add("保存草稿", "local-draft", {...command, originId, sourceRevision:revision});
    } else {
      if (revision !== hub.newsRevision) throw new Error("公告列表已更新，请重新载入要编辑的公告");
      const item = command.kind === "news" ? {
        title:command.title.trim(), body:command.body, category:command.category || selected?.category || "综合",
        date:command.date ?? selected?.date ?? new Date().toISOString().slice(0,10), format:command.format || selected?.format || "text",
      } : undefined;
      if (item && !item.title) throw new Error("请填写公告标题");
      p.summary = command.kind === "news-delete" ? "删除这条公告，并从登录器公告中移除" : command.kind === "news-move" ? "调整公告顺序" : "发布公告到登录器";
      if (hub.newsManager) {
        add(p.summary, "/api/v1/hub/news/entries", {
          action:command.kind === "news-delete" ? "delete" : command.kind === "news-move" ? "move" : "save",
          id:originId, ...(item ? {news:item}:{}), ...(command.kind === "news-move" ? {direction:command.direction}:{}),
        }, {headers:{"If-Match":`"${revision}"`}});
      } else {
        const news = structuredClone(hub.published?.news || []);
        const i = originId === "" ? -1 : Number(originId);
        if (i >= 0 && !news[i]) throw new Error("公告已变更，请刷新列表");
        if (command.kind === "news-delete") news.splice(i,1);
        else if (command.kind === "news-move") {
          const j=i+(command.direction === "up" ? -1:1);
          if (i>=0 && j>=0 && j<news.length) [news[i],news[j]]=[news[j],news[i]];
        } else {
          if (item!.format === "markdown") throw new Error("当前网关需要更新后才能发布 Markdown 公告");
          const {format:_,...plain}=item!;
          if (i>=0) news[i]=plain; else news.unshift(plain);
        }
        add(p.summary,"/api/v1/hub/news",news,{method:"PUT",headers:{"If-Match":`"${revision}"`}});
      }
      if (draft) p.draftId=draft.id;
    }
  } else if (command.kind === "sources") {
    const hub = api.meta.hub;
    if (!hub) throw new Error("公告与下载源尚未载入，请重试");
    const source = command.source || hub.sources?.[0];
    if (source) {
      const u = new URL(command.download);
      if (
        u.protocol !== "https:" ||
        u.username ||
        u.password ||
        u.search ||
        u.hash ||
        (u.pathname !== "/" && u.pathname !== "")
      )
        throw new Error("下载源须为 HTTPS 站点地址，不含路径、参数或凭据");
      const next = { ...source, endpoint: u.origin };
      const old = hub.sources?.find((s: DTO) => s.id === next.id);
      if (JSON.stringify(old) !== JSON.stringify(next))
        add("保存下载源", "/api/v1/hub/source", next, { method: "PUT" });
    }
    if (
      command.gameHost !== api.state.sources.gameHost ||
      command.gamePort !== api.state.sources.gamePort
    )
      add(
        "发布游戏连接",
        "/api/v1/hub/connection",
        { gameHost: command.gameHost, bootstrapPort: command.gamePort },
        {
          method: "PUT",
          headers: { "If-Match": `"${hub.connectionRevision}"` },
        },
      );
    p.summary = p.steps.map((s) => s.label).join("；");
  }
  if (!p.steps.length) throw new Error("没有需要保存的修改");
  return p;
}

export async function executeOperation(api: ConsoleAPI, p: Pending) {
  for (let i = 0; i < p.steps.length; i++) {
    const step = p.steps[i];
    if (step.done) continue;
    if (step.kind === "benefit-enable") {
      const created = p.steps[i - 1].result;
      if (!created?.id) throw new Error("尚未取得规则创建回执");
      step.path = `/api/v1/benefits/${created.id}/state`;
      step.body.revision = created.revision;
    }
    if (step.refreshRead && !step.refreshed) {
      const { data } = await api.http.fresh(step.refreshRead);
      step.body.revision = data.revision;
      delete step.body.planToken;
      step.body.definitionRevision = data.definitionRevision || "";
      const preview = await api.http.post(step.path + "/preview", step.body);
      step.body = {
        ...step.body,
        planToken: preview.planToken,
        definitionRevision:
          preview.definitionRevision || data.definitionRevision,
      };
      step.refreshed = true;
      api.persistPending();
    }
    if (step.path === "local-news-delete") {
      api.patch({news:api.state.news.filter(n=>n.id!==step.body.id)});
      sessionStorage.setItem("purplemagic-news-drafts-v1",JSON.stringify(api.state.news.filter(n=>!n.published)));
      step.done=true; api.persistPending(); continue;
    }
    if (step.path === "local-draft") {
      const n = step.body;
      const draft = {
        id: n.id?.startsWith("draft-") ? n.id : `draft-${n.id || p.id}`,
        title: n.title,
        body: n.body,
        published: false,
        category:n.category, date:n.date, format:n.format,
        originId: n.originId,
        sourceRevision: n.sourceRevision,
      };
      api.patch({
        news: [draft, ...api.state.news.filter((x) => x.id !== draft.id)],
      });
      sessionStorage.setItem(
        "purplemagic-news-drafts-v1",
        JSON.stringify(api.state.news.filter((x) => !x.published)),
      );
      step.done = true;
      api.persistPending();
      continue;
    }
    if (step.kind === "activities") {
      await executeActivitySave(api, step);
    } else if (step.kind === "task" && api.meta.features.backgroundMail) {
      await scheduleMail(api, step);
    } else if (step.kind === "task") {
      const taskPath = step.path.replace(/\/run$/, "");
      let task = (await api.http.fresh(taskPath)).data;
      // Read the permanent task before resubmitting; a lost response must not create a new job.
      while (task.pending > 0 || (step.body.retry && task.failed > 0)) {
        step.body.revision = task.revision;
        api.persistPending();
        try {
          await api.http.post(step.path, step.body, step.id);
        } catch (e) {
          if (!(e instanceof ApiError && e.status === 409)) throw e;
        }
        const next = (await api.http.fresh(taskPath)).data;
        step.body.retry = false;
        if (next.schedule === "active" || next.schedule === "completed") {
          task = next;
          break;
        }
        if (next.revision === task.revision)
          throw new Error("发放仍在处理中，请稍后查询回执");
        task = next;
      }
      step.result = task;
    } else {
      api.persistPending();
      const kind = balanceOperation(step.path);
      const targetAccountId = kind ? balanceAccountId(step.path, step.body) : undefined;
      const before = kind ? balanceSnapshot(api, kind, targetAccountId) : undefined;
      let retried = false;
      for (;;) {
        try {
          const response = await api.http.raw(
            step.path,
            step.method || "POST",
            step.body,
            step.id,
            undefined,
            step.headers,
          );
          step.result = response.data ?? response;
          if (step.path === "/api/v1/mail/send" &&
              (step.result?.failed !== 0 || step.result.sent !== step.body.recipients.length)) {
            throw new Error("部分收件人尚未确认投递，请使用原回执补发");
          }
          break;
        } catch (e) {
          // Campaign state writes are revision guarded; recover only the exact desired readback.
          if (
            e instanceof ApiError &&
            e.status === 409 &&
            step.path.match(/\/benefits\/[^/]+\/state$/)
          ) {
            const { data } = await api.http.fresh(
              step.path.replace(/\/state$/, ""),
            );
            if (data.enabled !== step.body.enabled) throw e;
            step.result = data;
            break;
          }
          if (!(e instanceof ApiError && e.status === 409 && e.code === "revision_conflict" && kind && !retried)) throw e;
          await refreshRevisionConflict(api, step.path, targetAccountId, before);
          const revision = balanceRevision(api, kind, targetAccountId);
          if (!revision) throw revisionConflictWithChangedBalance();
          step.body = { ...step.body, revision };
          // Gold commits carry a preview-bound plan token. Re-preview once
          // with the refreshed revision before retrying the same idempotent
          // commit key.
          if (kind === "gold" && step.body.planToken) {
            const { planToken: _old, ...previewBody } = step.body;
            const preview = await api.http.post(step.path + "/preview", previewBody);
            step.body = { ...step.body, planToken: preview.planToken };
          }
          retried = true;
        }
      }
    }
    if (step.result?.kind === "inventory-operation") {
      const receipt = step.result;
      api.patch({ items: api.state.items.flatMap(item => {
        const owns = receipt.ownerScope === "account" ? item.accountId === receipt.accountId : item.characterId === receipt.characterId;
        const change = owns && receipt.changes?.find((v: DTO) => v.container === item.remote?.container && v.slot === item.slot);
        if (!change) return [item];
        if (!change.after) return [];
        const after = change.after, a = after.attributes || {};
        return [{ ...item, id:after.itemId, name:after.name, count:Number(after.count), bound:after.bound,
          enhance:Number.isFinite(safeNumber(a.reinforce)) ? safeNumber(a.reinforce) : item.enhance, amplify:Number.isFinite(safeNumber(a.amplifyType)) ? safeNumber(a.amplifyType) : item.amplify, forge:Number.isFinite(safeNumber(a.forging)) ? safeNumber(a.forging) : item.forge,
          version:item.version + 1,
          remote: {...item.remote!, appliedRequestId:step.id, revision:change.revision, attributes:a, expiresAt:after.expiresAt, options:undefined} }];
      }) });
    }
    if (step.path.endsWith("/mailbox-operations")) {
      const deleted = new Set((step.body.items || []).map((v: DTO) => v.mailId));
      api.patch({mails:api.state.mails.filter(m => !deleted.has(m.id) || !step.path.includes(`/characters/${segment(m.characterId)}/`))});
    }
    if (step.result?.kind === "currency-adjustment") {
      const done = step.result;
      if (api.state.characters.find(c => c.id === api.current)?.accountId === done.accountId) {
        api.meta.resources.currency = { accountId: done.accountId, currency: done.currency || "cera", balance: done.after, revision: done.revision };
      }
      const panel = api.meta.accountPanel;
      if (panel && panel.accountId === done.accountId) {
        api.meta.accountPanel = {
          ...panel,
          currency: { accountId: done.accountId, currency: done.currency || "cera", balance: done.after, revision: done.revision },
          account: panel.account
            ? { ...panel.account, points: safeNumber(done.after), rawPoints: done.after }
            : undefined,
        };
      }
      api.patch({
        accounts: api.state.accounts.map(a =>
          a.id === done.accountId ? { ...a, points: safeNumber(done.after), rawPoints: done.after } : a
        ),
      });
    }
    if (step.result?.kind === "premium-grant") {
      if (api.state.characters.find(c => c.id === api.current)?.accountId === step.result.accountId) {
        api.meta.resources.premium = step.result;
      }
      const panel = api.meta.accountPanel;
      if (panel && panel.accountId === step.result.accountId) {
        api.meta.accountPanel = { ...panel, premium: step.result };
        api.publish();
      }
    }
    if (step.result?.kind === "rename-operation") {
      const renamed = step.result;
      api.patch({ characters: api.state.characters.map(c => c.id === renamed.characterId && c.accountId === renamed.accountId ? { ...c, name: renamed.after } : c) });
      api.syncRecentCharacter(renamed.characterId, { name: renamed.after });
    }
    if (step.result?.kind === "adventure-rename-operation") {
      const renamed = step.result;
      if (api.meta.resources.adventureName?.accountId === renamed.accountId) {
        api.meta.resources.adventureName = { accountId: renamed.accountId, name: renamed.after };
      }
      const panel = api.meta.accountPanel;
      if (panel && panel.accountId === renamed.accountId) {
        api.meta.accountPanel = {
          ...panel,
          adventureName: { accountId: renamed.accountId, name: renamed.after },
          account: panel.account ? { ...panel.account, adventureName: renamed.after } : undefined,
        };
      }
      api.patch({ accounts: api.state.accounts.map(a => a.id === renamed.accountId ? { ...a, adventureName: renamed.after } : a) });
    }
    if (step.result?.kind === "dungeon-quota-operation") {
      const done = step.result;
      if (api.current === done.characterId) {
        api.meta.resources.dungeonQuotas = {
          ...(api.meta.resources.dungeonQuotas?.characterId === done.characterId ? api.meta.resources.dungeonQuotas : {}),
          accountId: done.accountId,
          characterId: done.characterId,
          quotas: done.quotas,
          pvfChecksum: done.pvfChecksum,
          definitionRevision: done.definitionRevision,
          revision: done.revision,
        };
        api.publish();
      }
    }
    step.done = true;
    api.persistPending();
  }
}
