'use strict';
// The real exe against temporary tables in tempdb and a fake ETA on localhost.
//   node tests/e2e.js [path to SubmitServ.exe]
const http = require('node:http');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, execFileSync } = require('node:child_process');
const eta = require('../reference/eta-uuid.js');

const exe = process.argv[2] || path.join(__dirname, '../target/x86_64-win7-windows-msvc/release/SubmitServ.exe');
const home = fs.mkdtempSync(path.join(os.tmpdir(), 'submitserv-e2e-'));
const PORT = 18766;
const slow = process.env.SUBMITSERV_ODBC_DRIVER === 'SQL Server'; // the old driver takes seconds to connect here

function sql(text) {
  const file = path.join(home, 'q.sql');
  fs.writeFileSync(file, '\uFEFFSET NOCOUNT ON; SET QUOTED_IDENTIFIER ON;\n' + text);
  return execFileSync('sqlcmd', ['-S', 'localhost', '-E', '-C', '-d', 'tempdb', '-b', '-y', '0', '-i', file], { maxBuffer: 1e8 }).toString().trim();
}

function settings(limit = 2000, extra = {}) {
  const values = {
    client_id: 'test', client_secret: 'test', posserial: 'test', limit,
    server: 'Server=localhost;Database=tempdb;Integrated Security=True;TrustServerCertificate=True',
    BillingBatchSize: 100, BillingConcurrency: 4, WinCashBatchSize: 100, WinCashConcurrency: 4,
    ETATokenURL: `http://127.0.0.1:${PORT}/token`, ETAApiURL: `http://127.0.0.1:${PORT}/api/`, ...extra,
  };
  const xml = Object.entries(values).map(([k, v]) => `<${k}>${v}</${k}>`).join('');
  fs.writeFileSync(path.join(home, 'settings.xml'), `<Settings>${xml}</Settings>`);
}

// ---- fake ETA
let mode = 'ok';
let posts = [];
let calls = 0;
const server = http.createServer((req, res) => {
  let body = '';
  req.setEncoding('utf8');
  req.on('data', (d) => { body += d; });
  req.on('end', () => {
    const reply = (code, data) => { res.writeHead(code, { 'Content-Type': 'application/json' }); res.end(typeof data === 'string' ? data : JSON.stringify(data)); };
    if (req.url === '/token') {
      return mode === 'notoken' ? reply(400, { error: 'invalid_client' }) : reply(200, { access_token: 't', expires_in: 3600 });
    }
    posts.push(body);
    calls++;
    if (mode === 'timeout') return calls === 1 ? reply(504, '') : reply(422, { error: 'DUPLICATE_TEXT' });
    if (mode === 'refuse') return reply(400, 'REFUSED');
    const receipts = JSON.parse(body).receipts;
    const doc = (r) => ({ uuid: r.header.uuid, receiptNumber: r.header.receiptNumber });
    if (mode === 'partial' && receipts.length === 3) {
      // judges only the first receipt, and rejects it
      return reply(202, { submissionId: 'S', rejectedDocuments: [{ ...doc(receipts[0]), error: { message: 'x', details: [{ message: 'LONG '.repeat(40), propertyPath: '#/p' }] } }] });
    }
    reply(202, { submissionId: 'S', acceptedDocuments: receipts.map(doc) });
  });
});

function run(source, args, env = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(exe, ['--headless', source, ...args], { env: { ...process.env, SUBMITSERV_HOME: home, ...env } });
    let out = '';
    child.stdout.on('data', (d) => { out += d; });
    child.stderr.on('data', (d) => { out += d; });
    const timer = setTimeout(() => { child.kill(); reject(new Error('timed out\n' + out)); }, 240000);
    child.on('exit', (code) => { clearTimeout(timer); if (process.env.E2E_SHOW) console.log(out); code === 0 ? resolve(out) : reject(new Error(`exit ${code}\n${out}`)); });
  });
}

// ---- data
const pad = (n) => String(n).padStart(2, '0');
const stamp = (hoursAgo) => {
  const d = new Date(Date.now() - hoursAgo * 3600e3);
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
};
const fresh = stamp(1);
const old = stamp(30);
const payload = (id, date, net) => `{"receipts":[{"header":{"dateTimeIssued":"${date}","receiptNumber":"N${id}","uuid":"uuid${id}"},"seller":{"rin":"1"},"paymentMethod":"V","itemData":[{"netSale":${net},"totalSale":98.00000,"total":${net},"description":"فاتورة \\"x\\""}],"totalAmount":1.50}]}`;

let table;
let billing;
const insert = (id, date, net, error = '', job = 'NULL') =>
  `INSERT dbo.${table} VALUES(${id},${id},'N${id}',0,1,${billing ? 2 : 1},${billing ? 0 : 1},${job},N'${payload(id, date, net)}',NULL,NULL,NULL,'${error}'); INSERT dbo.EReceipt_Basic VALUES(${id},NULL,NULL);`;
const add = (...rows) => sql(rows.map((r) => insert(...r)).join('\n'));
const clear = () => { sql(`DELETE dbo.${table}; DELETE dbo.EReceipt_Basic;`); posts = []; calls = 0; };
const row = (id) => sql(`SELECT CONCAT(SubmitStatus,'|',IsSendTosubmit,'|',Error) FROM dbo.${table} WHERE LogID=${id}`);
const column = (id, name) => sql(`SELECT ${name} FROM dbo.${table} WHERE LogID=${id}`);
const posted = (id) => posts.some((b) => b.includes(`"N${id}"`));
const sent = () => posts.flatMap((b) => JSON.parse(b).receipts.map((r) => r.header.receiptNumber));
const bulk = (from, to) => sql(`
  ;WITH n AS (SELECT TOP (${to - from + 1}) CAST(${from - 1} + ROW_NUMBER() OVER (ORDER BY (SELECT 0)) AS int) i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
  INSERT dbo.${table} SELECT i, i, CONCAT('N',i), 0, 1, ${billing ? 2 : 1}, ${billing ? 0 : 1}, NULL,
    REPLACE(REPLACE(N'${payload('#', fresh, '10.0')}', 'N#', CONCAT('N',i)), 'uuid#', CONCAT('uuid',i)), NULL, NULL, NULL, '' FROM n;
  INSERT dbo.EReceipt_Basic SELECT LogID, NULL, NULL FROM dbo.${table} WHERE LogID BETWEEN ${from} AND ${to};`);

let bad = 0;
function check(what, got, want) {
  const ok = String(got) === String(want);
  if (!ok) bad++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${what}: ${got}${ok ? '' : `  (expected ${want})`}`);
}

const SENT = 'Sent to ETA, no answer saved';
const HELD_UNANSWERED = 'Held: sent without answer, check ETA portal';
const HELD_ACCEPTED = 'Held: accepted before, check ETA portal';
const NEGATIVE = 'Negative line, discount > sale @ #/itemData[0]';
const SAVED = '{"submissionId":"S","acceptedDocuments":[{"uuid":"x"}]}';

async function scenarios() {
  clear(); mode = 'timeout'; settings();
  add([1, fresh, '10.0'], [2, fresh, '-92.00000'], [3, old, '10.0', SENT], [4, fresh, '-5.0', 'Held: negative item line']);
  await run(billing ? 'billing' : 'wincash', ['--seconds', slow ? '25' : '4']);
  const source = billing ? 'billing' : 'wincash';
  check('504/422 keeps pending + note', row(1), '1|0|' + SENT);
  check('negative failed with error', row(2), '3|1|' + NEGATIVE);
  check('earlier held negative failed', row(4), '3|1|' + NEGATIVE);
  check('old, sent before: held', row(3), '1|0|' + HELD_UNANSWERED);
  check('only the sendable one posted', [posted(1), posted(2), posted(3), posted(4)], 'true,false,false,false');
  check('422 text in file', fs.readFileSync(path.join(home, 'eta_errors.log'), 'utf8').includes('DUPLICATE_TEXT'), true);

  mode = 'ok';
  await run(source, ['--one-batch']);
  check('resent and accepted', row(1), '2|1|');
  check('same UUID', column(1, 'ETAUUID'), 'uuid1');
  check('QR text', column(1, 'ETAQRCode'), `https://invoicing.eta.gov.eg/receipts/search/uuid1/share/${fresh}Z#Total:1.50,IssuerRIN:1`);
  check('EReceipt_Basic updated', sql('SELECT ETAUUID FROM dbo.EReceipt_Basic WHERE EReceiptID=1'), 'uuid1');

  clear(); mode = 'notoken';
  add([6, fresh, '10.0']);
  await run(source, ['--seconds', slow ? '20' : '3']);
  check('no token: released, note removed', row(6), '1|0|');

  clear(); mode = 'ok';
  add([7, old, '10.0']);
  await run(source, ['--one-batch']);
  const raw = posts.length ? eta.receiptsOf(posts[0])[0] : '{}';
  const header = JSON.parse(raw).header || {};
  check('old receipt: new UUID matches the toolkit rule', header.uuid === eta.generateUuid(raw), true);
  check('old receipt: new date, payment C', [header.dateTimeIssued > stamp(5), JSON.parse(raw).paymentMethod], 'true,C');
  check('old receipt: numbers and Arabic text unchanged', raw.includes('"totalSale":98.00000') && raw.includes('فاتورة \\"x\\"'), true);
  check('old receipt: stored payload is what was sent', column(7, 'ETARequestPayload').includes(header.uuid), true);
  check('old receipt: accepted', row(7), '2|1|');

  clear();
  add([10, old, '10.0'], [11, fresh, '10.0']);
  sql(`UPDATE dbo.${table} SET ETAResponsePayload=N'${SAVED}', ETAUUID=CONCAT('uuid',LogID)`);
  await run(source, ['--one-batch']);
  check('accepted before + old: held', row(10), '1|0|' + HELD_ACCEPTED);
  check('accepted before + old: not sent, acceptance kept', [posted(10), column(10, 'ETAResponsePayload') === SAVED], 'false,true');
  check('accepted before + fresh: same UUID', [row(11), column(11, 'ETAUUID')], '2|1|,uuid11');
  add([12, fresh, '10.0']);
  sql(`UPDATE dbo.${table} SET ETAResponsePayload=N'${SAVED}' WHERE LogID=12`);
  mode = 'refuse';
  await run(source, ['--one-batch']);
  check('accepted before, resend refused: held', row(12), '1|0|' + HELD_ACCEPTED);
  check('acceptance kept', column(12, 'ETAResponsePayload') === SAVED, true);

  // one submitter, so the three receipts travel in one request
  // box unticked: an old, accepted and held receipt is sent again with a new UUID
  clear(); mode = 'ok'; settings(2000, { HoldAcceptedBefore: false });
  add([13, old, '10.0', HELD_ACCEPTED]);
  sql(`UPDATE dbo.${table} SET ETAResponsePayload=N'${SAVED}', ETAUUID='uuid13' WHERE LogID=13`);
  await run(source, ['--one-batch']);
  check('unticked: held receipt sent and accepted', [posted(13), row(13)], 'true,2|1|');
  check('unticked: new UUID', column(13, 'ETAUUID').length, 64);
  settings();

  clear(); mode = 'partial'; settings(2000, { BillingConcurrency: 1, WinCashConcurrency: 1 });
  add([20, fresh, '10.0'], [21, fresh, '10.0'], [22, fresh, '10.0']);
  await run(source, ['--one-batch']);
  check('no verdict: resent separately', [row(21), row(22)].map((r) => r.slice(0, 4)), '2|1|,2|1|');
  check('rejected with error', row(20).startsWith('3|1|LONG'), true);
  if (billing) check('Error cut to the column width', column(20, 'LEN(Error)') <= 50, true);

  clear(); mode = 'ok'; settings();
  bulk(1, 801);
  await run(source, ['--one-batch']);
  check('bulk: all accepted', sql(`SELECT COUNT(*) FROM dbo.${table} WHERE SubmitStatus=2`), 801);
  check('bulk: none sent twice', [sent().length, new Set(sent()).size], '801,801');
  check('bulk: at most 100 per request', Math.max(...posts.map((b) => JSON.parse(b).receipts.length)) <= 100, true);

  clear();
  bulk(1, 4000);
  settings(100000);
  const both = await Promise.all([run(source, ['--one-batch']), run(source, ['--one-batch'])]);
  if (sent().length !== 4000) console.log(both.join('\n'), sql(`SELECT CONCAT(SubmitStatus,'|',IsSendTosubmit,'|',COUNT(*)) FROM dbo.${table} GROUP BY SubmitStatus, IsSendTosubmit`));
  check('two programs at once: every receipt once', [sent().length, new Set(sent()).size], '4000,4000');

  clear(); settings();
  add([30, fresh, '10.0', '', 5], [31, fresh, '10.0', '', 6]);
  await run(source, ['--one-batch']);
  check('all jobs when no Job ID', [row(30), row(31)], '2|1|,2|1|');

  clear();
  add([40, fresh, '10.0']);
  const spill = path.join(home, billing ? 'billing_unwritten.jsonl' : 'wincash_unwritten.jsonl');
  fs.writeFileSync(spill, JSON.stringify({ LogID: 40, EReceiptID: 40, ETAUUID: 'saved', ETAQRCode: 'q', ETAResponsePayload: 'r', Error: '', Outcome: 0 }) + '\n');
  await run(source, ['--one-batch']);
  check('saved results replayed at start', [row(40), column(40, 'ETAUUID'), fs.existsSync(spill), posted(40)], '2|1|,saved,false,false');
}

(async () => {
  await new Promise((r) => server.listen(PORT, '127.0.0.1', r));
  try {
    for (const name of ['EReceipt_Logs_Billing', 'EReceipt_Logs']) {
      table = name;
      billing = name.endsWith('Billing');
      console.log('== ' + table);
      const drop = `DROP TABLE IF EXISTS dbo.${table}; DROP TABLE IF EXISTS dbo.EReceipt_Basic;`;
      sql(drop + `
        CREATE TABLE dbo.${table}(LogID bigint PRIMARY KEY, EReceiptID bigint, EReceiptNumber ${billing ? 'nvarchar' : 'varchar'}(100), IsSendTosubmit bit, SubmitStatus tinyint,
          EReceiptSource tinyint, IsWincashSubmit bit, JobID bigint, ETARequestPayload nvarchar(max), ETAResponsePayload nvarchar(max), ETAQRCode varchar(500), ETAUUID varchar(200), Error varchar(${billing ? 50 : 'max'}));
        CREATE TABLE dbo.EReceipt_Basic(EReceiptID bigint PRIMARY KEY, ETAUUID varchar(max), ETAQRCode varchar(max));`);
      try {
        await scenarios();
      } finally {
        sql(drop);
      }
    }
  } finally {
    server.close();
    fs.rmSync(home, { recursive: true, force: true });
  }
  console.log(bad === 0 ? 'ALL PASS' : `${bad} FAILED`);
  process.exit(bad);
})().catch((e) => { console.error(e.message || e); process.exit(1); });
