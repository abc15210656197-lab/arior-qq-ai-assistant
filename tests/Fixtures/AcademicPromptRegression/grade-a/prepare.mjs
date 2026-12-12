// Offline fixture adapter. Never opens a chat archive or calls a model.
import { createHash } from 'node:crypto';
import { readFileSync, readdirSync, mkdirSync, mkdtempSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import assert from 'node:assert/strict';

const cases = fileURLToPath(new URL('./cases/', import.meta.url));
const root = 'D:/QQ-AI-Assistant/Audit/academic-prompt-regression/grade-a';
const args = process.argv.slice(2);
assert(args.length === 0 || (args.length === 1 && args[0] === '--export'), '只支持 --export 或不带参数');
const exporting = args.length === 1;
const json = file => JSON.parse(readFileSync(file, 'utf8'));
const hash = obj => createHash('sha256').update(JSON.stringify(obj)).digest('hex');
function required(value, field) {
  assert(typeof value === 'string' && value.trim() && !value.includes('<'), '缺字段或仍有占位符 ' + field);
}
function time(value) {
  assert(/(Z|[+-]\d\d:\d\d)$/.test(value) && Number.isFinite(Date.parse(value)), '时间必须包含时区');
  return Date.parse(value);
}
function validateExpected(expected, step) {
  assert(Array.isArray(expected.cards) && Array.isArray(expected.must_not) && expected.must_not.length, step + ' 缺卡片或禁错项');
  for (const card of expected.cards) required(card.ref, 'ref');
  for (const rule of expected.must_not) required(rule, 'must_not');
}
function prepare(id) {
  assert(/^A-\d{4}$/.test(id), '无效题号 ' + id);
  const read = name => json(join(cases, id, name + '.json'));
  const input = read('input'), expected = read('expected'), focus = read('focus');
  assert.equal(focus.grade, 'A', id + ' 未达到 A 级');
  assert.equal(focus.version, 1);
  assert(/^EV-\d{4}$/.test(focus.evidence_id));
  for (const key of ['category', 'family', 'observed', 'guidance', 'limits']) required(focus[key], key);
  assert.deepEqual(Object.keys(input).sort(), ['batches', 'learned_rules', 'profile', 'reject_rules', 'saved_items']);
  assert(!/"(?:expect|expected|grading|grade|focus|checks|evidence_id|guidance|must_not|origin|category|observed|fail_if)":/.test(JSON.stringify(input)), '输入混入判分信息');
  assert(input.batches.length && focus.checks.length);
  assert.deepEqual(Object.keys(expected.steps).sort(), input.batches.map(b => b.step).sort(), id + ' 批次与判分不对应');
  const messages = new Map(), checkIds = new Set();
  let last = -Infinity;
  const batches = input.batches.map(({step, ...batch}, i) => {
    assert.equal(step, 'b' + (i + 1));
    assert(batch.messages.length && time(batch.at) >= last, step + ' 空批次或整理时间倒退');
    last = time(batch.at);
    for (const msg of batch.messages) {
      required(msg.text, 'text');
      required(msg.group, 'group');
      assert(/^m\d+$/.test(msg.id) && !messages.has(msg.id), '消息编号错误或重复');
      assert(['official', 'community'].includes(msg.group_kind));
      assert(time(msg.at) <= last, '消息晚于本批整理时间');
      if (msg.reply_to) assert(messages.has(msg.reply_to), '回复目标尚未出现');
      for (const link of msg.links ?? []) assert(/^https:\/\/example\.(org|com|net)\//.test(link.url), '仅使用虚构网页');
      messages.set(msg.id, i + 1);
    }
    validateExpected(expected.steps[step], step);
    return {...batch, expect: expected.steps[step]};
  });
  validateExpected(expected.final, 'final');
  required(expected.grading, 'grading');
  for (const check of focus.checks) {
    assert(/^F\d+$/.test(check.id) && !checkIds.has(check.id), '重点编号错误或重复');
    checkIds.add(check.id);
    const index = check.step === 'final' ? batches.length : input.batches.findIndex(b => b.step === check.step) + 1;
    assert(index && check.messages.length && check.messages.every(m => messages.get(m) <= index), '重点引用了不存在或未来的消息');
    for (const key of ['inspect', 'fail_if', 'accept']) required(check[key], key);
  }
  const fingerprint = hash({id, input, expected, focus});
  if (exporting) {
    const receipt = json(join(root, 'evidence', focus.evidence_id + '.json'));
    assert.equal(receipt.id, focus.evidence_id);
    assert.equal(receipt.grade, 'A');
    assert.equal(receipt.case_sha256, fingerprint, id + ' 题目或判据已改变，请复核凭据');
    for (const key of ['card', 'explicit_guidance', 'same_item', 'time_bound', 'synthetic_only'])
      assert.equal(receipt.checked[key], true, '未完成核对 ' + key);
    for (const key of ['card_sha256', 'guidance_sha256', 'event_sha256'])
      assert(/^[0-9a-f]{64}$/.test(receipt[key]), '缺少证据摘要 ' + key);
  }
  const runner = {id, category: focus.category, origin: 'A 级合成回归 ' + id,
    ...input, batches, expect_final: expected.final, grading: expected.grading};
  return {id, fingerprint, runner};
}
const rows = readdirSync(cases, {withFileTypes:true}).filter(d => d.isDirectory()).map(d => d.name).sort().map(prepare);
assert(rows.length, '空题库');
for (const {id, fingerprint} of rows) console.log(id, fingerprint);
if (exporting) {
  const runs = join(root, 'runs');
  mkdirSync(runs, {recursive:true});
  const dir = mkdtempSync(join(runs, 'run-'));
  const path = join(dir, 'runner.jsonl');
  writeFileSync(path, rows.map(r => JSON.stringify(r.runner) + '\n').join(''), {flag:'wx'});
  writeFileSync(join(dir, 'manifest.json'), JSON.stringify(rows.map(({id, fingerprint}) => ({id, fingerprint})), null, 2) + '\n', {flag:'wx'});
  console.log(path);
}
