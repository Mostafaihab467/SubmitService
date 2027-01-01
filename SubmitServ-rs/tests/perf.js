'use strict';
// Speed and memory: N receipts from tempdb to a fake ETA on localhost.   node tests/perf.js [receipts] [chars] [etaDelayMs] [finishedRows] [index]   (PERF_EXE: another exe)
const http = require('node:http');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn, execFileSync } = require('node:child_process');

const [count, chars, delay] = [Number(process.argv[2] || 20000), Number(process.argv[3] || 2500), Number(process.argv[4] || 300)];
const finished = Number(process.argv[5] || 0); // rows already done, ahead of the pending ones
const index = process.argv[6] === 'index';
const exe = process.env.PERF_EXE || path.join(__dirname, '../target/x86_64-win7-windows-msvc/release/SubmitServ.exe');
const home = fs.mkdtempSync(path.join(os.tmpdir(), 'submitserv-perf-'));
const sql = (text) => { const file = path.join(home, 'q.sql'); fs.writeFileSync(file, 'SET NOCOUNT ON; SET QUOTED_IDENTIFIER ON; ' + text); return execFileSync('sqlcmd', ['-S', 'localhost', '-E', '-C', '-d', 'tempdb', '-b', '-h', '-1', '-W', '-i', file]).toString().trim(); };
const drop = 'DROP TABLE IF EXISTS dbo.EReceipt_Logs_Billing; DROP TABLE IF EXISTS dbo.EReceipt_Basic;';

const server = http.createServer((req, res) => {
  const chunks = [];
  req.on('data', (d) => chunks.push(d));
  req.on('end', () => {
    if (req.url === '/token') return res.end('{"access_token":"t","expires_in":3600}');
    const docs = JSON.parse(Buffer.concat(chunks)).receipts.map((r) => ({ uuid: r.header.uuid, receiptNumber: r.header.receiptNumber }));
    setTimeout(() => res.end(JSON.stringify({ submissionId: 'S', acceptedDocuments: docs })), delay);
  });
});

server.listen(18767, '127.0.0.1', () => {
  const now = new Date(Date.now() - 3600e3);
  const date = new Date(now - now.getTimezoneOffset() * 60e3).toISOString().slice(0, 19);
  const payload = `{"receipts":[{"header":{"dateTimeIssued":"${date}","receiptNumber":"N#","uuid":"U#"},"seller":{"rin":"1"},"itemData":[{"netSale":1.0,"total":1.0,"description":"${'x'.repeat(chars - 200)}"}],"totalAmount":1.0}]}`;
  sql(`${drop}
    CREATE TABLE dbo.EReceipt_Logs_Billing(LogID bigint PRIMARY KEY, EReceiptID bigint, EReceiptNumber varchar(100), IsSendTosubmit bit, SubmitStatus tinyint, EReceiptSource tinyint, IsWincashSubmit bit, JobID bigint, ETARequestPayload nvarchar(max), ETAResponsePayload nvarchar(max), ETAQRCode varchar(500), ETAUUID varchar(200), Error varchar(50));
    CREATE TABLE dbo.EReceipt_Basic(EReceiptID bigint PRIMARY KEY, ETAUUID varchar(max), ETAQRCode varchar(max));
    ;WITH n AS (SELECT TOP (${count}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 0)) AS int) i FROM sys.all_objects a CROSS JOIN sys.all_objects b)
    INSERT dbo.EReceipt_Logs_Billing SELECT i, i, CONCAT('N',i), 0, 1, 2, 0, NULL, REPLACE(REPLACE(CAST(N'${payload}' AS nvarchar(max)), 'N#', CONCAT('N',i)), 'U#', CONCAT('U',i)), NULL, NULL, NULL, '' FROM n;
    UPDATE dbo.EReceipt_Logs_Billing SET LogID = LogID WHERE 1 = 0;
    ;WITH n AS (SELECT TOP (${finished}) CAST(ROW_NUMBER() OVER (ORDER BY (SELECT 0)) AS int) i FROM sys.all_columns a CROSS JOIN sys.all_columns b)
    INSERT dbo.EReceipt_Logs_Billing WITH (TABLOCK) SELECT -i, -i, 'done', 1, 2, 2, 0, NULL, REPLICATE(N'x', 500), NULL, NULL, NULL, '' FROM n;
    ${index ? 'CREATE INDEX IX_p ON dbo.EReceipt_Logs_Billing (LogID) INCLUDE (EReceiptSource, EReceiptID, JobID) WHERE SubmitStatus = 1 AND IsSendTosubmit = 0;' : ''}
    INSERT dbo.EReceipt_Basic SELECT LogID, NULL, NULL FROM dbo.EReceipt_Logs_Billing;`);
  const xml = `<Settings><client_id>t</client_id><client_secret>t</client_secret><limit>100000</limit><server>Server=localhost;Database=tempdb;Integrated Security=True;TrustServerCertificate=True</server><BillingBatchSize>100</BillingBatchSize><BillingConcurrency>8</BillingConcurrency><ETATokenURL>http://127.0.0.1:18767/token</ETATokenURL><ETAApiURL>http://127.0.0.1:18767/api/</ETAApiURL></Settings>`;
  fs.writeFileSync(path.join(home, 'settings.xml'), xml);
  const started = Date.now();
  const child = spawn(exe, ['--headless', 'billing', '--one-batch'], { env: { ...process.env, SUBMITSERV_HOME: home }, stdio: 'ignore' });
  // peak working set, read from Windows while the process runs
  const watch = spawn('powershell', ['-NoProfile', '-Command', `$p = Get-Process -Id ${child.pid}; $m = 0; while (-not $p.HasExited) { $p.Refresh(); if ($p.PeakWorkingSet64 -gt $m) { $m = $p.PeakWorkingSet64 }; Start-Sleep -Milliseconds 50 }; [int]($m / 1MB)`]);
  let peak = '';
  watch.stdout.on('data', (d) => { peak += d; });
  child.on('exit', () => {
    const seconds = (Date.now() - started) / 1000;
    watch.on('close', () => {
      const accepted = sql('SELECT COUNT(*) FROM dbo.EReceipt_Logs_Billing WHERE SubmitStatus=2 AND LogID > 0');
      console.log(`${accepted}/${count} accepted, ${chars} chars each, fake ETA delay ${delay} ms, ${finished} finished rows${index ? ', with index' : ''}: ${seconds.toFixed(1)} s = ${(count / seconds).toFixed(0)} receipts/s, peak memory ${peak.trim()} MB`);
      sql(drop);
      server.close();
      fs.rmSync(home, { recursive: true, force: true });
    });
  });
});
