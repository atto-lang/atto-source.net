// Transactions over several event-sourced actors, in a .NET program.
//   node --test ci/event-sourced-transactions.mjs     HOST is a built Transactions.cs, and LLVM the
//                                                     checkout that has the shared rows
// ci/test-event-sourced-actors.sh runs it.
import {after, test} from 'node:test';
import assert from 'node:assert/strict';
import {execFile, spawn} from 'node:child_process';
import {once} from 'node:events';
import {mkdtempSync, readFileSync, rmSync} from 'node:fs';
import {tmpdir} from 'node:os';
import {join} from 'node:path';
import {createInterface} from 'node:readline';
import {DatabaseSync} from 'node:sqlite';
import {promisify} from 'node:util';

const host = process.env.HOST, vectors = join(process.env.LLVM, 'tests/fixtures/event-sourced-actor-v1/transaction-vectors-v1.json');
const dir = mkdtempSync(join(tmpdir(), 'atto-net-transactions-'));
const running = new Set();
after(() => {
  for (const child of running) child.kill('SIGKILL');
  rmSync(dir, {recursive: true, force: true});
});
function query(file, sql) {
  const db = new DatabaseSync(file, {readOnly: true});
  try { return db.prepare(sql).all(); } finally { db.close(); }
}

for (const number of [1, 3]) test(`several programs can open new files at the same moment, ${number} at once`, async () => {
  const programs = Array.from({length: 8}, () => {
    const child = spawn(host, ['open'], {stdio: ['pipe', 'pipe', 'inherit']});
    running.add(child);
    return {child, lines: createInterface({input: child.stdout})[Symbol.asyncIterator]()};
  });
  const answers = () => Promise.all(programs.map(async ({lines}) => (await lines.next()).value));
  assert.deepEqual(await answers(), Array(8).fill('ready'));
  for (let i = 0; i < 50; i++) {
    const files = Array.from({length: number}, (_, file) => join(dir, `new-${number}-${i}-${file}.db`)).join();
    for (const {child} of programs) child.stdin.write(`${files}\n`);
    assert.deepEqual(await answers(), Array(8).fill('ok'), `file ${i}`);
  }
  await Promise.all(programs.map(async ({child}) => {
    const ended = once(child, 'exit');
    child.stdin.end();
    assert.deepEqual(await ended, [0, null]);
    running.delete(child);
  }));
});

test('the file has the rows of the Rust journal', async () => {
  const file = join(dir, 'rows.db');
  await promisify(execFile)(host, ['steps', file, vectors]);
  const tables = {streams: 'id', events: 'stream,sequence', operations: 'stream,head,operation', outbox: 'entry'};
  const plain = value => value instanceof Uint8Array ? {blob: Buffer.from(value).toString('hex')} : String(value);
  const rows = Object.fromEntries(Object.entries(tables).map(([table, order]) => [table, query(file, `SELECT * FROM ${table} ORDER BY ${order}`)
    .map(row => Object.fromEntries(Object.entries(row).map(([key, value]) => [key, plain(value)])))]));
  assert.deepEqual(rows, JSON.parse(readFileSync(vectors, 'utf8')).rows);
});

for (const number of [1, 3]) test(`random kills never leave half a transfer, and lose no answer, ${number} files`, {timeout: 240_000}, async () => {
  const files = Array.from({length: number}, (_, i) => join(dir, `kills-${number}-${i}.db`)), count = 5, kills = 15, acknowledged = new Map();
  // What every account must have, from the names of the transfers that are stored. In several
  // files, a transfer is stored once one actor has it, and the others follow when they are opened.
  const stored = complete => {
    const found = new Map(), all = new Map();
    for (const file of files)
      for (const {operation, yes} of query(file, "SELECT operation, substr(reply,1,1)=x'01' AS yes FROM operations WHERE operation LIKE 't-%'"))
        all.set(operation, [...all.get(operation) ?? [], yes]);
    for (const [operation, parts] of all) {
      const yes = parts.filter(one => one === 1).length;
      if (number === 1 || complete(operation)) {
        assert(yes === 0 || yes === 2, operation);
        assert(parts.length === 2 || (number > 1 && yes === 0), operation);
      }
      found.set(operation, yes > 0 ? 'Committed' : 'Refused');
    }
    const balances = Array(count).fill(1000);
    for (const [operation, status] of found) {
      const [from, to, amount] = operation.split('-').slice(3).map(Number);
      if (status === 'Committed') { balances[from] -= amount; balances[to] += amount; }
    }
    return [found, balances];
  };
  for (let run = 0; run <= kills; run++) {
    const expected = run ? stored(() => false)[1] : Array(count).fill(1000);
    const child = spawn(host, ['move', files.join(), String(count), String(run)], {stdio: ['ignore', 'pipe', 'inherit']});
    running.add(child);
    const ended = once(child, 'exit'), balances = [];
    let left = 2 + Math.floor(Math.random() * 20);
    for await (const line of createInterface({input: child.stdout})) {
      const [word, name, value] = line.split(' ');
      if (word === 'open') {
        balances[name] = Number(value);
        if (balances.length === count) assert.deepEqual(balances, expected, `run ${run}`);
      } else {
        acknowledged.set(name, value);
        if (--left === 0) setTimeout(() => child.kill('SIGKILL'), Math.random() * 10);
      }
    }
    assert.equal((await ended)[1], 'SIGKILL', 'it runs until it is killed');
    running.delete(child);
    assert.equal(balances.length, count);
    // This run has opened all accounts, so those before it have no open transfers any more.
    const [found] = stored(operation => Number(operation.split('-')[1]) < run);
    for (const [name, status] of acknowledged) assert.equal(found.get(name), status, name);
  }
  const [found] = stored(() => false), refused = [...found.values()].filter(status => status === 'Refused').length;
  console.log(`${kills + 1} kills, ${acknowledged.size} answers, ${found.size - acknowledged.size} stored without one, ${refused} refused, ${number} files`);
  assert(acknowledged.size >= 2 * kills && refused > 0 && refused < found.size);
  if (number > 1) assert(files.every(file => query(file, 'SELECT count(*) AS n FROM events')[0].n > 0), 'every file has accounts');
});

test('a transfer between files ends, although nobody opens its accounts', {timeout: 60_000}, async () => {
  const files = Array.from({length: 3}, (_, i) => join(dir, `stuck-${i}.db`));
  const waiting = () => files.reduce((sum, file) => sum + query(file, 'SELECT count(*) AS n FROM prepared')[0].n, 0);
  const begin = async (word, ready) => {
    const child = spawn(host, [word, files.join()], {stdio: ['pipe', 'pipe', 'inherit']}), ended = once(child, 'exit');
    running.add(child);
    assert.equal((await createInterface({input: child.stdout})[Symbol.asyncIterator]().next()).value, ready);
    return [child, ended];
  };
  const [stuck, killed] = await begin('stuck', 'holding');
  stuck.kill('SIGKILL');
  await killed;
  assert(waiting() > 0);
  const [idle, ended] = await begin('idle', 'ready');
  while (waiting() > 0) await new Promise(done => setTimeout(done, 200));
  idle.stdin.end();
  assert.deepEqual(await ended, [0, null]);
  // It was given up, so no account has changed.
  for (const file of files) assert.deepEqual(query(file, "SELECT 1 FROM events WHERE operation='stuck'"), []);
});

test('files in another order, or alone, are refused', async () => {
  const [one, two] = ['order-1.db', 'order-2.db'].map(name => join(dir, name));
  const child = spawn(host, ['open'], {stdio: ['pipe', 'pipe', 'inherit']}), lines = createInterface({input: child.stdout})[Symbol.asyncIterator]();
  running.add(child);
  await lines.next();
  for (const [files, answer] of [[[one, two], /^ok$/], [[one, two], /^ok$/], [[two, one], /^JOURNAL_ORDER/], [[one], /^ONE_OF_SEVERAL_JOURNALS$/], [[one, one], /^SAME_JOURNAL_TWICE$/]]) {
    child.stdin.write(files.join() + '\n');
    assert.match((await lines.next()).value, answer);
  }
  child.stdin.end();
});
