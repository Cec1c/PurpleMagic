import test from 'node:test';
import assert from 'node:assert/strict';
import { build } from 'esbuild';
import { backendMetadata, nativeOperation, nativeOperationExpired } from '../src/api/backend.ts';
const { outputFiles } = await build({ entryPoints: ['src/api/console.ts'], bundle: true, platform: 'node', format: 'esm', write: false });
const { ConsoleAPI } = await import('data:text/javascript;base64,' + Buffer.from(outputFiles[0].text).toString('base64'));

test('backend metadata retains the 90 default and validates optional 95 metadata', () => {
  assert.deepEqual(backendMetadata({}), {gameLine:'s5a3',maxLevel:90,pvfChecksum:''});
  assert.equal(backendMetadata({gameLine:'s5a9',maxLevel:95}).maxLevel,95);
  for (const maxLevel of [0,-1,1.5,NaN,999]) assert.equal(backendMetadata({maxLevel}).maxLevel,90);
});

test('boot and embedded login preserve s5a9 capabilities and max level', async () => {
  const cap={features:{},csrfToken:'fixture-csrf',gameLine:'s5a9',maxLevel:95,pvfChecksum:'a'.repeat(64)};
  for (const login of [false,true]) {
    const api=new ConsoleAPI(()=>{});
    const requests=[];
    api.http.fetcher=async(path)=>{requests.push(path);return new Response(JSON.stringify(path==='/api/auth/login'?{authenticated:true,capabilities:cap}:{data:cap}));};
    if(login)await api.login('fixture-login');else await api.boot();
    assert.equal(api.meta.gameLine,'s5a9');assert.equal(api.meta.maxLevel,95);assert.equal(api.meta.pvfChecksum,cap.pvfChecksum);
    if(login)assert.deepEqual(requests,['/api/auth/login']);
  }
});

test('manual operations have independent keys and transmission retries retain frozen bodies', () => {
  const body={confirm:true,planToken:'fixture-signed-plan'};
  const one=nativeOperation('/api/v1/grants',body,'grant');body.planToken='changed';
  const restored=JSON.parse(JSON.stringify(one));
  assert.equal(restored.key,one.key);assert.equal(restored.body.planToken,'fixture-signed-plan');
  const two=nativeOperation(one.path,one.body,one.label);
  assert.notEqual(two.key,one.key);
  assert.equal(nativeOperation('/api/v1/accounts/alpha/password',{password:'fixture'},'password',true).ephemeral,true);
});

test('s5a9 section refresh never calls unsupported growth, queue or local catalog endpoints', async () => {
  const api=new ConsoleAPI(()=>{});api.meta.authenticated=true;api.meta.gameLine='s5a9';
  api.http.fetcher=async()=>{throw new Error('unexpected request');};
  for(const section of ['inventory','gm','mail','quests','benefits','activities','settings','system'])await api.enter(section,true);
  assert.equal(api.meta.resources.nativeRefresh.revision,8);
});

test('expired confirmations cannot replay beyond upstream retention while new operations remain available', () => {
  const one = nativeOperation('/api/v1/notice', {text:'fixture'}, 'notice');
  const restored = JSON.parse(JSON.stringify(one));
  assert.equal(restored.createdAt, one.createdAt);
  assert.equal(nativeOperationExpired(restored, one.createdAt + 899999), false);
  assert.equal(nativeOperationExpired(restored, one.createdAt + 900000), true);
  assert.equal(nativeOperationExpired({...one, createdAt: undefined}), true);
  assert.equal(nativeOperationExpired(one, one.createdAt - 1), true);
  const next = nativeOperation(one.path, one.body, one.label);
  assert.notEqual(next.key, one.key);
  assert.equal(nativeOperationExpired(next, next.createdAt), false);
});
