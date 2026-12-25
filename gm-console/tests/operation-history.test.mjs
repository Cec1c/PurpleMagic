import test from 'node:test';
import assert from 'node:assert/strict';
import { build } from 'esbuild';
const { outputFiles } = await build({entryPoints:['src/api/console.ts'],bundle:true,platform:'node',format:'esm',write:false});
const { ConsoleAPI } = await import('data:text/javascript;base64,'+Buffer.from(outputFiles[0].text).toString('base64'));
const storage = new Map();
globalThis.sessionStorage = {getItem:k=>storage.get(k)??null,setItem:(k,v)=>storage.set(k,v),removeItem:k=>storage.delete(k)};
const response = data => new Response(JSON.stringify({data}));
const selection = {accounts:[],characters:[]};
const command = name => ({kind:'benefit-create',name,gold:0,rewardKind:'cera',cera:1,grantScope:'account',enabled:false,scope:'future'});
function api() {
 const a = new ConsoleAPI(()=>{});a.character=async()=>{};a.enter=async()=>{};return a;
}

function balanceFixture() {
 const a = api();
 a.current = '10';
 a.state.characters = [{id:'10',accountId:'a',name:'角色',gold:100}];
 a.state.accounts = [{id:'a',name:'账号',points:100,rawPoints:'100'}];
 a.meta.features = {'gold.write':true,'gold.read':true,'currency.write':true,'currency.read':true};
 a.meta.resources.gold = {accountId:'a',balance:'100',revision:'old-gold'};
 a.meta.resources.currency = {accountId:'a',balance:'100',revision:'old-currency'};
 return a;
}
const conflict = () => new Response(JSON.stringify({error:{code:'revision_conflict',message:'changed',retryable:false}}),{status:409,headers:{'Content-Type':'application/json'}});

test('failed operation releases the workspace; completed operations are pruned while unfinished ones stay recoverable',async()=>{
 storage.clear();const a=api();const calls=[];
 a.http.fetcher=async(path,init)=>{calls.push({path,body:init.body,id:init.headers['Idempotency-Key']});throw Error('queue unavailable');};
 await a.prepare(command('first'),selection);const first=a.meta.pending;
 first.steps.unshift({id:'finished-step',label:'finished',path:'/already-done',body:{},done:true,result:{requestId:'permanent'}});
 await assert.rejects(a.confirm());a.dismissPending();assert.equal(a.meta.pending,undefined);
 await a.prepare(command('second'),selection);
 a.http.fetcher=async()=>response({id:'second-receipt'});await a.confirm();a.dismissPending();
 const restored=api();restored.restore();assert.equal(restored.operationReceipts().length,1);
 assert.equal(restored.operationReceipts()[0].id,first.id);
 restored.openPending(first.id);assert.equal(restored.meta.pending.steps[0].result.requestId,'permanent');
 restored.http.fetcher=async(path,init)=>{calls.push({path,body:init.body,id:init.headers['Idempotency-Key']});return response({id:'first-receipt'});};
 await restored.confirm(first.id);assert.deepEqual(calls[0],calls[1]);assert.equal(calls.length,2);
 assert.equal(restored.meta.pending.completed,true);assert.equal(restored.operationReceipts().length,0);
});

test('gold preview refreshes an unchanged balance and retries once with the new revision',async()=>{
 storage.clear();const a=balanceFixture(),calls=[];let preview=0;
 a.http.fetcher=async(path,init)=>{
  calls.push([path,init.method,init.body && JSON.parse(init.body)]);
  if (init.method === 'GET') return response({characterId:'10',accountId:'a',balance:'100',revision:'fresh-gold'});
  if (++preview === 1) return conflict();
  return response({receipt:{kind:'character-gold-operation',revision:'fresh-gold'},planToken:'plan'});
 };
 await a.prepare({kind:'character-gold',characterId:'10',gold:200},selection);
 assert.deepEqual(calls.map(x=>x[0]),['/api/v1/characters/10/gold-operations/preview','/api/v1/characters/10/gold','/api/v1/characters/10/gold-operations/preview']);
 assert.equal(calls[2][2].revision,'fresh-gold');
});

test('currency confirmation refreshes an unchanged balance and retries once, while changed balance stays a conflict',async()=>{
 storage.clear();const a=balanceFixture(),calls=[];let commit=0;
 a.http.fetcher=async(path,init)=>{
  calls.push([path,init.method,init.body && JSON.parse(init.body)]);
  if (init.method === 'GET') return response({accountId:'a',currency:'cera',balance:'100',revision:'fresh-currency'});
  if (++commit === 1) return conflict();
  return response({kind:'currency-adjustment',accountId:'a',after:'150',revision:'done'});
 };
 await a.prepare({kind:'account-currency',accountId:'a',mode:'add',amountText:'50',standalone:true},selection);
 await a.confirm();
 assert.equal(calls.filter(x=>x[1] === 'POST').length,2);
 assert.equal(calls.find(x=>x[1] === 'POST' && x[2].revision === 'fresh-currency')?.[2].revision,'fresh-currency');

 const changed=balanceFixture();let reads=0;
 changed.http.fetcher=async(path,init)=>{
  if (init.method === 'GET') { reads++; return response({accountId:'a',currency:'cera',balance:'101',revision:'changed'}); }
  return conflict();
 };
 await changed.prepare({kind:'account-currency',accountId:'a',mode:'add',amountText:'50',standalone:true},selection);
 await assert.rejects(changed.confirm(),e=>e.code === 'revision_conflict' && /余额已变化/.test(e.message));
 assert.equal(reads,1);

 // Standalone account-panel adjustment when another character (or no character) is selected must refresh the path accountId.
 const panelApi=api();
 panelApi.current='99';
 panelApi.state.characters=[{id:'99',accountId:'other',name:'其他角色',gold:10}];
 panelApi.state.accounts=[{id:'other',name:'其他账号',points:999,rawPoints:'999'},{id:'acct-b',name:'目标账号',points:200,rawPoints:'200'}];
 panelApi.meta.features={'currency.write':true,'currency.read':true};
 panelApi.meta.resources.currency={accountId:'other',balance:'999',revision:'other-rev'};
 panelApi.meta.accountPanel={accountId:'acct-b',loading:false,error:'',currency:{accountId:'acct-b',balance:'200',revision:'old-b'},account:{id:'acct-b',name:'目标账号',points:200,rawPoints:'200'}};
 const panelCalls=[];let panelCommit=0;
 panelApi.http.fetcher=async(path,init)=>{
  panelCalls.push([path,init.method,init.body && JSON.parse(init.body)]);
  if (init.method === 'GET') return response({accountId:'acct-b',currency:'cera',balance:'200',revision:'fresh-b'});
  if (++panelCommit === 1) return conflict();
  return response({kind:'currency-adjustment',accountId:'acct-b',after:'250',revision:'done-b'});
 };
 await panelApi.prepare({kind:'account-currency',accountId:'acct-b',mode:'add',amountText:'50',standalone:true},selection);
 await panelApi.confirm();
 assert.deepEqual(panelCalls.filter(x=>x[1]==='GET').map(x=>x[0]),['/api/v1/accounts/acct-b/currency']);
 assert.equal(panelCalls.filter(x=>x[1]==='POST')[1][2].revision,'fresh-b');
});

test('old single-receipt storage migrates without blocking a new preparation',async()=>{
 storage.clear();const legacy={id:'legacy-request',title:'old',target:'role',summary:'mail',confirmed:true,hidden:true,error:'lost response',steps:[{id:'legacy-step',path:'/api/v1/tasks/old/run',label:'mail',body:{revision:0},attempted:true}]};
 storage.set('purplemagic-pending-v1',JSON.stringify(legacy));const a=api();a.restore();
 await a.prepare(command('new'),selection);assert.deepEqual(a.meta.operationHistory[0],legacy);
 assert.equal(storage.has('purplemagic-pending-v1'),false);assert.ok(storage.has('purplemagic-operations-v2'));
 a.cancel();a.openPending(legacy.id);assert.equal(a.meta.pending.steps[0].id,'legacy-step');
});

test('in-flight execution stays serialized while closing and opening receipt details and does not archive once completed',async()=>{
 storage.clear();const a=api();let release;
 await a.prepare(command('active'),selection);const active=a.meta.pending;
 a.http.fetcher=()=>new Promise(r=>release=r);const execution=a.confirm();a.dismissPending();
 await a.prepare(command('blocked only while running'),selection);assert.equal(a.meta.pending,active);
 a.openPending('another-id');assert.equal(a.meta.pending,active);assert.equal(a.meta.busy,true);
 release(response({id:'ok'}));await execution;await a.prepare(command('after'),selection);
 assert.notEqual(a.meta.pending.id,active.id);assert.equal(a.meta.operationHistory.length,0);
});

test('an old generic retry cannot execute a different operation awaiting confirmation',async()=>{
 storage.clear();const a=api();let writes=0;
 a.http.fetcher=async()=>{writes++;throw Error('lost response');};
 await a.prepare(command('first'),selection);const id=a.meta.pending.id;
 await a.guard(()=>a.confirm(id));a.dismissPending();await a.prepare(command('second'),selection);
 await a.retry();assert.equal(writes,1);assert.equal(a.meta.pending.confirmed,false);
});

test('completed and rejected receipts remain available after closing',async()=>{
 storage.clear();const a=api();a.http.fetcher=async()=>new Response(JSON.stringify({error:{code:'revision_conflict',message:'changed'}}),{status:409});
 await a.prepare(command('rejected'),selection);const id=a.meta.pending.id;
 await assert.rejects(a.confirm());a.cancel();assert.equal(a.meta.operationHistory[0].rejected,true);
 a.openPending(id);assert.equal(a.meta.pending.rejected,true);assert.equal(a.meta.pending.error,'changed');
});

function receipt(id, extra={}) {
 return {id,title:'edit',target:'fixture',summary:'inventory',confirmed:true,steps:[{id:id+'-0',path:'/api/v1/characters/10/inventory-operations',label:'edit',body:{accountId:'fixture',items:[{container:'shared',slot:354,revision:'reviewed'}],options:{count:'5446'},pvfChecksum:'approved',planToken:'expired'},attempted:true}],...extra};
}

test('deleting current and archived terminal receipts persists locally without business requests',async()=>{
 storage.clear();const a=api();a.http.fetcher=async()=>{assert.fail('cleanup must not call the server');};
 a.meta.pending=receipt('rejected',{rejected:true,error:'occupied'});a.meta.error='occupied';
 a.meta.operationHistory=[receipt('success',{completed:true}),receipt('older',{rejected:true})];
 a.deleteReceipt('rejected');assert.equal(a.meta.pending,undefined);assert.equal(a.meta.error,'');
 a.deleteReceipt('success');a.deleteReceipt('missing');
 const restored=api();restored.restore();assert.deepEqual(restored.operationReceipts().map(p=>p.id),['older']);
 restored.clearReceipts();const empty=api();empty.restore();assert.deepEqual(empty.operationReceipts(),[]);
 await a.prepare(command('next'),selection);assert.equal(a.meta.pending.confirmed,false);
});

test('bulk cleanup removes rejected receipts while retaining unknown/in-flight requests and auto-pruning completed ones',async()=>{
 storage.clear();const a=api();let release;
 await a.prepare(command('running'),selection);const running=a.meta.pending;
 a.meta.operationHistory=[receipt('failed',{rejected:true}),receipt('success',{completed:true}),receipt('unknown',{error:'lost response'})];
 a.http.fetcher=()=>new Promise(r=>release=r);const execution=a.confirm();
 a.deleteReceipt(running.id);a.clearReceipts(true);
 assert.equal(a.meta.pending,running);assert.deepEqual(a.meta.operationHistory.map(p=>p.id),['unknown']);
 release(response({id:'ok'}));await execution;a.clearReceipts();
 const restored=api();restored.restore();assert.deepEqual(restored.operationReceipts().map(p=>p.id),['unknown']);
});

test('an interrupted receipt can be explicitly removed without retrying or deleting server data',async()=>{
 storage.clear();const a=api();a.meta.pending=receipt('unknown',{error:'timeout'});
 a.http.fetcher=async()=>assert.fail('local removal must not send requests');
 a.deleteReceipt('unknown');await a.confirm('unknown');assert.equal(a.meta.pending,undefined);
 const restored=api();restored.restore();assert.deepEqual(restored.operationReceipts(),[]);
});

test('clearing an old rejection makes its generic retry harmless to the next operation',async()=>{
 storage.clear();const a=api();let writes=0;
 a.http.fetcher=async()=>{writes++;return new Response(JSON.stringify({error:{code:'character_online',message:'occupied'}}),{status:409});};
 await a.prepare(command('first'),selection);const id=a.meta.pending.id;
 await a.guard(()=>a.confirm(id));a.clearReceipts(true);await a.prepare(command('next'),selection);
 await a.retry();assert.equal(writes,1);assert.equal(a.meta.pending.confirmed,false);
});

test('repreview rejected inventory preserves reviewed values and creates a new identity for confirmation',async()=>{
 storage.clear();const a=api();a.meta.pending=receipt('old',{rejected:true,error:'expired',errorCode:'plan_expired'});
 const posts=[];a.http.fetcher=async(path,init)=>{posts.push({path,body:JSON.parse(init.body),key:init.headers['Idempotency-Key']});return response({planToken:'fresh',receipt:{changes:[]},forceAvailable:true});};
 assert.equal(a.canRepreviewInventory(),true);await a.repreviewInventory('old');
 const p=a.meta.pending;assert.notEqual(p.id,'old');assert.notEqual(p.steps[0].id,'old-0');
 assert.equal(p.confirmed,false);assert.equal(p.rejected,false);assert.equal(p.steps[0].attempted,false);assert.equal(p.inventoryForceAvailable,true);
 assert.equal(posts.length,1);assert.ok(posts[0].path.endsWith('/preview'));assert.equal(posts[0].key,undefined);
 const {planToken,...reviewed}=receipt('old').steps[0].body;assert.deepEqual(posts[0].body,reviewed);
 assert.deepEqual(p.steps[0].body,{...reviewed,planToken:'fresh'});
 await a.confirm('old');assert.equal(posts.length,1);
 const restored=api();restored.restore();assert.equal(restored.meta.pending.id,p.id);assert.equal(restored.meta.pending.steps[0].body.planToken,'fresh');
});

test('failed repreview preserves the old request; unknown outcomes and changed items cannot be re-signed',async()=>{
 storage.clear();const a=api();a.meta.pending=receipt('old',{rejected:true,error:'occupied',errorCode:'character_online'});
 const original=JSON.stringify(a.meta.pending);a.http.fetcher=async()=>new Response(JSON.stringify({error:{code:'revision_conflict',message:'changed'}}),{status:409});
 await assert.rejects(a.repreviewInventory('old'));assert.equal(JSON.stringify(a.meta.pending),original);assert.equal(a.meta.busy,false);
 a.http.fetcher=async()=>assert.fail('unknown or changed request must not be re-signed');
 for(const patch of [{rejected:false,errorCode:'timeout'},{rejected:true,errorCode:'revision_conflict'},{rejected:true,errorCode:'pvf_conflict'},{rejected:true,completed:true,errorCode:'plan_expired'}]) {
  a.meta.pending=receipt('old',patch);assert.equal(a.canRepreviewInventory(),false);await a.repreviewInventory('old');
 }
});
