import test from 'node:test';
import assert from 'node:assert/strict';
import { createRequire } from 'node:module';
import { createElement } from 'react';
import { renderToStaticMarkup } from 'react-dom/server';
import { build } from 'esbuild';

async function bundle(entry) {
  const { outputFiles } = await build({entryPoints:[entry],bundle:true,platform:'node',format:'cjs',write:false,packages:'external'});
  const mod = {exports:{}};
  new Function('require','module','exports',outputFiles[0].text)(createRequire(import.meta.url),mod,mod.exports);
  return mod.exports;
}
const { catalogItem, itemDetail, itemParams } = await bundle('src/api/catalog.ts');
const { ItemIcon } = await bundle('src/catalog/ItemIcon.tsx');
const { mailSlots, mailPlan, initialFilters } = await bundle('src/catalog/model.ts');

test('known icon miss never renders an image, hashes are lazy and content addressed', () => {
  const render = iconKey => renderToStaticMarkup(createElement(ItemIcon, {id:'42', iconKey}));
  assert.doesNotMatch(render(''), /<img/);
  assert.doesNotMatch(render('../bad'), /<img/);
  assert.match(render('1234567890abcdef'), /src="\/console\/icons\/h\/1234567890abcdef.webp"/);
  assert.match(render('1234567890abcdef'), /loading="lazy"/);
});

test('filters retain job zero, unmarked rarity and the current occupational filter', () => {
  const params = new URLSearchParams(itemParams({...initialFilters, match:true, grades:[-1,5,6], stack:'single'},'0'));
  assert.equal(params.get('usableJob'), '0');
  assert.equal(params.get('rarity'), '-1,5,6');
  assert.equal(params.get('stack'), 'non_stackable');
  assert.equal(params.get('expiration'), 'active');
});

test('visual slot plan preserves unlimited stacks and splits quantities across envelopes', () => {
  const lines = [
    {item:catalogItem({kind:'equipment',stackLimit:'0'}),count:9},
    {item:catalogItem({kind:'stackable',stackLimit:'100'}),count:250},
    {item:catalogItem({kind:'stackable',stackLimit:'0'}),count:50000},
  ];
  assert.deepEqual(mailPlan(lines),{slots:13,mails:2});
  assert.deepEqual(mailSlots(lines,1).map(v => v.count), [100,50,50000]);
});

test('item details evict the least recently used after 200, isolate PVF generations', async () => {
  let reads = 0;
  const api = {http:{pvfChecksum:'first',get:async () => ({data:{read:++reads}})}};
  const load = n => itemDetail(api,n,new AbortController().signal);
  for(let i=1;i<=200;i++) await load(i);
  assert.equal((await load(1)).read,1);
  await load(201);
  assert.equal((await load(2)).read,202);
  api.http.pvfChecksum = 'next';
  assert.equal((await load(1)).read,203);
});
