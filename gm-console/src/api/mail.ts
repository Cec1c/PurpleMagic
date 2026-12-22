import type { ConsoleAPI } from "./console";
import type { Command, Selection } from "../domain";
import type { DTO, Pending, Step } from "./model";
import { ApiError, segment } from "./http";
import { itemExpirationLabel } from "../item-expiration";
import { canEnhanceAttachment, canForgeAttachment, isSingleCountEquipment } from "../item-picker";

// Stop starting work after an error, but drain already-started requests before
// returning. Results keep attachment order regardless of response order.
export async function mapMailBatch<T, R>(rows: T[], run: (row: T, index: number) => Promise<R>): Promise<R[]> {
  const out = new Array<R>(rows.length);
  let cursor = 0, failed = false, error: unknown;
  await Promise.all(Array.from({ length: Math.min(4, rows.length) }, async () => {
    while (!failed && cursor < rows.length) {
      const index = cursor++;
      try { out[index] = await run(rows[index], index); }
      catch (e) { failed = true; error ??= e; }
    }
  }));
  if (failed) throw error;
  return out;
}

export async function prepareMail(api: ConsoleAPI, command: Extract<Command, {kind: "mail"}>, selection: Selection, p: Pending) {
  if (api.meta.features["mail.write"] === false) throw new Error("当前会话没有邮件发放权限");
  if (!command.title.trim()) throw new Error("请填写邮件标题");
  for (const a of command.items) {
    if (!/^[1-9][0-9]*$/.test(a.id) || !Number.isSafeInteger(a.count) || a.count < 1 || a.count > 2147483647)
      throw new Error("请核对物品 ID 与数量");
    if (canEnhanceAttachment(a) && a.enhance !== undefined && !Number.isNaN(a.enhance)) {
      if (!Number.isInteger(a.enhance) || a.enhance < 0 || a.enhance > 31)
        throw new Error("强化等级须为 0–31 的整数");
    }
    if (canForgeAttachment(a) && a.forge !== undefined && !Number.isNaN(a.forge)) {
      if (!Number.isInteger(a.forge) || a.forge < 0 || a.forge > 8)
        throw new Error("锻造等级须为 0–8 的整数");
    }
  }
  const recipients = await api.resolveSelection(selection);
  if (!recipients.length) throw new Error("请先选择收件人");
  const targets = recipients.map(c => ({ accountId: c.accountId, characterId: c.id }));
  // Bound the recoverable plan before expanding counts supplied by the operator.
  // Giant equipment counts must never allocate a count-sized array in the browser.
  const direct = api.meta.features["mail.direct"];
  const multi = direct && api.meta.features["mail.multiAttachment"];
  const groups = Math.ceil(targets.length / 20);
  let slotTotal = 0;
  const slots = command.items.flatMap(a => {
    const limit = isSingleCountEquipment(a) ? 1 : a.stackLimit || 2147483647;
    if (!Number.isSafeInteger(limit) || limit < 1) throw new Error("物品堆叠上限无效");
    const size = Math.ceil(a.count / limit);
    slotTotal += size;
    if (slotTotal * groups > 10000) throw new Error("发放计划超过本地回执容量，请分次发送");
    return Array.from({ length: size }, (_, i) => ({ ...a, count: Math.min(limit, a.count - i * limit) }));
  });
  p.title = command.quick ? "确认快发" : "确认发送邮件";
  p.mail = { items: command.items, body: command.body, quick: !!command.quick };
  if (direct && (multi || targets.length <= 20)) {
    const attachments = slots.map(a => ({ itemId: a.id, count: a.count, options: {
      reinforce: canEnhanceAttachment(a) && Number.isFinite(a.enhance) ? a.enhance : 0,
      forgingLevel: canForgeAttachment(a) && Number.isFinite(a.forge) ? a.forge : 0,
      amplifyType: canEnhanceAttachment(a) ? a.amplifyType || 0 : 0, expireDays: 0, equipmentQuality: "default",
    } }));
    const pvfChecksum = attachments.length
      ? api.http.pvfChecksum || (await api.http.get<{ pvfChecksum: string }>("/api/v1/query-generation")).data.pvfChecksum
      : "";
    if (attachments.length && !pvfChecksum) throw new Error("物品库版本尚未就绪，请刷新页面");
    p.target = recipients.length + " 个收件角色";
    p.recipients = recipients.map(c => ({ id: c.id, accountId: c.accountId, name: c.name }));
    const batches = Math.ceil(attachments.length / 10) || 1;
    const mails = multi ? batches : Math.max(1, attachments.length);
    p.summary = command.title + " · 每人 " + mails + " 封邮件 · 每人金币 " + command.gold.toLocaleString()
      + (mails > 1 ? "（金币仅随第一封）" : "") + (multi ? " · 每封最多 10 槽" : " · 每个附件单独一封");
    for (let group = 0; group < groups; group++) {
      const recipients = targets.slice(group * 20, (group + 1) * 20);
      for (let i = 0; i < batches; i++) {
        const batch = attachments.slice(i * 10, (i + 1) * 10);
        p.steps.push({
          id: p.id + "-send-" + group + "-" + i, path: "/api/v1/mail/send",
          label: (groups > 1 ? "收件组 " + (group + 1) + " · " : "") + "第 " + (i + 1) + " / " + batches + " 批 · " + batch.length + " 个附件",
          body: { recipients, title: command.title, body: command.body, gold: i === 0 ? command.gold : 0, attachments: batch, pvfChecksum },
        });
      }
    }
    return;
  }
  const owners = new Map(recipients.map(c => [c.id, c.accountId]));
  p.target = `${recipients.length} 个收件角色`;
  // All previews validate the item and its options on the server. One fresh
  // generation is sufficient for the whole batch; no per-item options lookup.
  const options: DTO = command.items.length
    ? (await api.http.get(`/api/v1/items/${segment(command.items[0].id)}/grant-options`)).data : {};
  const attachments = slots.length ? slots : [null];
  const prepared = await mapMailBatch(attachments, async (a, i) => {
    const reward: DTO = { title: command.title, body: command.body, gold: i === 0 ? command.gold : 0, recipients: targets };
    const reinforce = a && canEnhanceAttachment(a) && a.enhance !== undefined && !Number.isNaN(a.enhance) ? a.enhance : 0;
    const forgingLevel = a && canForgeAttachment(a) && a.forge !== undefined && !Number.isNaN(a.forge) ? a.forge : 0;
    if (a) Object.assign(reward, { itemId: a.id, count: a.count, pvfChecksum: options.pvfChecksum,
      options: { reinforce, amplifyType: canEnhanceAttachment(a) ? a.amplifyType || 0 : 0, forgingLevel, expireDays: 0, equipmentQuality: "default" } });
    const job = await api.http.post("/api/v1/mail/preview", reward, `${p.id}-preview-${i}`);
    const { data } = await api.http.get(`/api/v1/tasks/${job.id}/confirmation`);
    const names = (data.recipients || []).map((v: DTO) => ({ id: v.characterId, name: v.name, accountId: v.accountId }));
    if (names.length !== recipients.length || new Set(names.map((v: DTO) => v.id)).size !== recipients.length ||
      names.some((v: DTO) => owners.get(v.id) !== v.accountId)) throw new Error("收件名单已变更，请重新选择");
    let expiry = a?.expiration;
    const actual = job.reward?.attachments?.[0];
    if (a && actual && Object.hasOwn(actual, "expiresAt")) {
      const timestamp = actual.expiresAt ? Date.parse(actual.expiresAt) / 1000 : 0;
      if (Number.isFinite(timestamp)) expiry = { known: true, absoluteExpireTime: timestamp, usablePeriodDays: 0 };
    } else if (i === 0 && options.expiration) expiry = { known: true, absoluteExpireTime: options.expiration.defaultExpireTime || 0, usablePeriodDays: options.expiration.usablePeriodDays || 0 };
    const upgradeSuffix = `${reinforce > 0 ? ` · +${reinforce}` : ""}${forgingLevel > 0 ? ` · 锻造 ${forgingLevel}` : ""}`;
    const step: Step = { id: `${p.id}-${i}`, label: `邮件 ${i + 1} / ${attachments.length}${a ? ` · ${a.name}（ID ${a.id}）× ${a.count}${upgradeSuffix} · ${itemExpirationLabel(expiry)}` : ""}`,
      path: `/api/v1/tasks/${job.id}/run`, body: { revision: job.revision, confirm: true, retry: false }, kind: "task", result: job };
    return { step, names };
  });
  p.steps.push(...prepared.map(v => v.step));
  p.recipients = prepared[0].names;
  p.summary = `${command.title}；每人金币 ${command.gold.toLocaleString()}；${attachments.length} 封邮件${attachments.length > 1 ? "（每种附件一封，金币仅随第一封）" : ""}`;
}

export async function scheduleMail(api: ConsoleAPI, step: Step) {
  const taskPath = step.path.replace(/\/(run|schedule)$/, "");
  // Persist intent first. Reloads and lost replies always reuse this task ID.
  if (step.attempted) {
    const task = (await api.http.get(taskPath)).data;
    if (task.schedule === "active" || task.schedule === "completed" || (task.pending === 0 && (!step.body.retry || task.failed === 0))) {
      step.result = task;
      return;
    }
    step.body.revision = task.revision;
  }
  step.attempted = true;
  api.persistPending();
  try { step.result = await api.http.post(taskPath + "/schedule", step.body, step.id); }
  catch (e) {
    if (!(e instanceof ApiError && e.status === 409)) throw e;
    const task = (await api.http.get(taskPath)).data;
    if (task.schedule !== "active" && task.schedule !== "completed") throw e;
    step.result = task;
  }
}
