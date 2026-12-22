import test from 'node:test';
import assert from 'node:assert/strict';
import {build} from 'esbuild';
const {outputFiles}=await build({entryPoints:['src/api/console.ts'],bundle:true,platform:'node',format:'esm',write:false});
const {ConsoleAPI}=await import('data:text/javascript;base64,'+Buffer.from(outputFiles[0].text).toString('base64'));
globalThis.sessionStorage={getItem:()=>null,setItem:()=>{},removeItem:()=>{}};
const response=data=>Response.json({data});
const selection={accounts:[],characters:['10']};
function fixture(){const a=new ConsoleAPI(()=>{});a.meta.features['mail.direct']=true;a.state.characters=[{id:'10',accountId:'a',name:'角色'}];a.http.applyCapabilities({pvfChecksum:'a'.repeat(64),features:{'query.cacheGeneration':true}});return a;}
const command={kind:'mail',title:'补给',body:'正文',gold:5,items:[{id:'1',name:'一',count:2},{id:'2',name:'二',count:1}]};

test('small mail confirms once and sends all attachments in one HTTP request; partial replay preserves identity',async()=>{
 const a=fixture(),calls=[];a.http.fetcher=async(path,init)=>{calls.push({path,key:init.headers['Idempotency-Key'],body:JSON.parse(init.body)});return response({id:'operation',sent:calls.length===1?0:1,failed:calls.length===1?1:0,total:1,results:[]});};
 await a.prepare(command,selection);assert.equal(calls.length,0);const pending=a.meta.pending;
 await assert.rejects(a.confirm(),/补发/);assert.equal(pending.rejected,false);
 await a.confirm();assert.equal(pending.completed,true);assert.deepEqual(calls[0],calls[1]);assert.equal(calls[0].path,'/api/v1/mail/send');assert.equal(calls[0].body.attachments.length,2);assert.equal(calls[0].body.gold,5);
});

test('ten-slot batches keep gold and idempotency scoped to their recipient group', async () => {
  const a = fixture(), calls = [];
  a.meta.features['mail.multiAttachment'] = true;
  a.state.characters = Array.from({length: 21}, (_, i) => ({id: String(i+1), name:'角色'+i, accountId:'a'}));
  const selected = {accounts:[], characters:a.state.characters.map(v => v.id)};
  const mail = {...command, items: [
    {id:'1', name:'武器', kind:'equipment', subtype:'weapon', count:9, enhance:5, forge:3, amplifyType:4},
    {id:'2', name:'材料', kind:'stackable', stackLimit:100, count:250},
  ]};
  a.http.fetcher = async (path, init) => {
    const body = JSON.parse(init.body);
    calls.push({path, key:init.headers['Idempotency-Key'], body});
    const total = body.recipients.length, failed = calls.length === 2 ? 1 : 0;
    return response({sent:total-failed, failed, total});
  };
  const p = await a.prepare(mail, selected);
  assert.equal(calls.length, 0);
  assert.match(p.summary, /每人 2 封邮件/);
  assert.deepEqual(p.steps.map(s => s.body.recipients.length), [20,20,1,1]);
  assert.deepEqual(p.steps.map(s => s.body.gold), [5,0,5,0]);
  assert.deepEqual(p.steps.map(s => s.body.attachments.length), [10,2,10,2]);
  assert.deepEqual(p.steps[0].body.attachments.map(v => v.count), [...Array(9).fill(1),100]);
  assert.deepEqual(p.steps[1].body.attachments.map(v => v.count), [100,50]);
  assert.equal(p.steps[0].body.attachments[0].options.forgingLevel, 3);
  assert.equal(p.steps[0].body.attachments[0].options.amplifyType, 4);
  await assert.rejects(a.confirm(), /补发/);
  assert.equal(calls.length, 2);
  assert.equal(p.steps[0].done, true);
  assert.equal(a.meta.resources.directReceipts, undefined);
  await a.confirm();
  assert.equal(p.completed, true);
  assert.equal(calls.length, 5);
  assert.deepEqual(calls[1], calls[2]);
  assert.equal(new Set(calls.map(c => c.key)).size, 4);
  assert.equal(a.meta.resources.directReceipts.rows.length, 1);
});

test('old gateway counts one envelope per slot and manual mail denies disabled writes', async () => {
  const a = fixture();
  const p = await a.prepare({...command, quick:true}, selection);
  assert.match(p.summary, /每人 2 封邮件/);
  assert.doesNotMatch(p.summary, /最多 10 槽/);
  assert.equal(p.title, '确认快发');
  a.meta.features['mail.write'] = false;
  await assert.rejects(a.prepare(command, selection), /没有邮件发放权限/);
});

test('zero-slot mail stays one step and unbounded equipment expansion is rejected before allocation', async () => {
  const a = fixture();
  a.meta.features['mail.multiAttachment'] = true;
  const p = await a.prepare({...command, items:[]}, selection);
  assert.equal(p.steps.length, 1);
  assert.equal(p.steps[0].body.gold, 5);
  assert.deepEqual(p.steps[0].body.attachments, []);
  await assert.rejects(a.prepare({...command, items:[{id:'1',kind:'equipment',count:2147483647}]},selection), /分次/);
});

test('legacy preview validates the expanded slots and includes gold only once', async () => {
  const a = fixture();
  delete a.meta.features['mail.direct'];
  const previews = [];
  a.http.get = async path => {
    if (path.endsWith('/grant-options')) return {data:{pvfChecksum:'b'.repeat(64)}};
    assert.match(path, /confirmation$/);
    return {data:{recipients:[{characterId:'10',accountId:'a',name:'角色'}]}};
  };
  a.http.post = async (path, body) => {
    assert.equal(path, '/api/v1/mail/preview');
    previews.push(body);
    return {id:String(previews.length),revision:'v1'};
  };
  const p = await a.prepare({...command, items:[{...command.items[0], count:12, stackLimit:10}]}, selection);
  assert.deepEqual(previews.map(v => [v.count,v.gold]), [[10,5],[2,0]]);
  assert.deepEqual(p.steps.map(s => s.path), ['/api/v1/tasks/1/run','/api/v1/tasks/2/run']);
});

test('a lost reply survives a reload with the same payload and request key', async () => {
  const storage = new Map(), original = globalThis.sessionStorage;
  globalThis.sessionStorage = {
    getItem: key => storage.get(key) ?? null,
    setItem: (key, value) => storage.set(key, value),
    removeItem: key => storage.delete(key),
  };
  try {
    const a = fixture(), calls = [];
    a.meta.features['mail.multiAttachment'] = true;
    const send = async (path, init) => {
      calls.push([path,init.headers['Idempotency-Key'],init.body]);
      if (calls.length === 1) throw new Error('lost response');
      return response({sent:1, failed:0, total:1});
    };
    a.http.fetcher = send;
    const planned = await a.prepare(command, selection);
    await assert.rejects(a.confirm());
    const restored = fixture();
    restored.http.fetcher = send;
    restored.restore();
    assert.equal(restored.meta.pending.id, planned.id);
    await restored.confirm();
    assert.equal(restored.meta.pending.completed, true);
    assert.deepEqual(calls[0], calls[1]);
    assert.equal(calls.length, 2);
  } finally {
    globalThis.sessionStorage = original;
  }
});
