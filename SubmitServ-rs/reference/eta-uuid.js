'use strict';
// ETA e-receipt UUID and QR text, as computed by ETA.eReceipt.IntegrationToolkit 3.1.0.
// Written from its behaviour (reverse engineered). No dependencies.
//
//   node eta-uuid.js payload.json      -> prints the stored and the computed UUID of each receipt
const crypto = require('node:crypto');

// ---- 1. Parse, keeping every value exactly as written -----------------------
// JSON.parse cannot be used: it turns 10.50000 into 10.5 and decodes \" and \u0041,
// and both change the hash.
function parse(text) {
  let i = 0;
  const fail = () => { throw new Error(`invalid JSON at position ${i}`); };
  const space = () => { while (i < text.length && ' \t\r\n'.includes(text[i])) i++; };
  const expect = (c) => { space(); if (text[i] !== c) fail(); i++; };

  function string() {
    space();
    const start = i;
    if (text[i] !== '"') fail();
    for (i++; i < text.length && text[i] !== '"'; i++) if (text[i] === '\\') i++;
    if (i >= text.length) fail();
    i++;
    return { type: 'string', raw: text.slice(start, i), start, end: i };
  }

  function value() {
    space();
    const start = i;
    if (text[i] === '"') return string();
    if (text[i] === '{' || text[i] === '[') {
      const isObject = text[i] === '{';
      const close = isObject ? '}' : ']';
      const items = [];
      i++;
      for (space(); text[i] !== close; space()) {
        if (isObject) {
          const name = JSON.parse(string().raw);
          expect(':');
          items.push([name, value()]);
        } else {
          items.push(value());
        }
        space();
        if (text[i] === ',') i++;
        else if (text[i] !== close) fail();
      }
      i++;
      return { type: isObject ? 'object' : 'array', items, start, end: i };
    }
    while (i < text.length && !' \t\r\n,:{}[]"'.includes(text[i])) i++; // number, true, false, null
    if (i === start) fail();
    return { type: 'literal', raw: text.slice(start, i), start, end: i };
  }

  const root = value();
  space();
  if (i !== text.length) fail();
  return root;
}

// ---- 2. Canonical text ------------------------------------------------------
//   property            "NAME" + value                 (name upper-cased)
//   string              the raw JSON string, with its quotes and escapes
//   number/bool/null    "raw text"
//   object              its properties in their original order
//   array               "NAME" + ("NAME" + element) for each element
//   "signatures"        left out
function canonical(node, arrayName = '') {
  switch (node.type) {
    case 'string':
      return node.raw;
    case 'literal':
      return `"${node.raw}"`;
    case 'object':
      return node.items
        .filter(([name]) => name.toLowerCase() !== 'signatures')
        .map(([name, child]) => `"${name.toUpperCase()}"` + canonical(child, name.toUpperCase()))
        .join('');
    case 'array':
      // elements of a nested array get an empty name
      return node.items.map((child) => `"${arrayName}"` + canonical(child)).join('');
    default:
      throw new Error('unknown node');
  }
}

const member = (node, name) => node?.type === 'object' ? node.items.find(([n]) => n === name)?.[1] : undefined;
const textOf = (node) => node === undefined ? '' : node.type === 'string' ? JSON.parse(node.raw) : node.raw;

// ---- 3. Hash ----------------------------------------------------------------
const sha256 = (s) => crypto.createHash('sha256').update(s, 'utf8').digest('hex');

/** The receipt JSON text with header.uuid replaced; everything else is untouched. */
function setUuid(receiptJson, uuid) {
  const slot = member(member(parse(receiptJson), 'header'), 'uuid');
  if (!slot) throw new Error('the receipt has no header.uuid');
  return receiptJson.slice(0, slot.start) + JSON.stringify(uuid) + receiptJson.slice(slot.end);
}

/** UUID of ONE receipt object (not the {"receipts":[...]} wrapper). header.uuid counts as "". */
function generateUuid(receiptJson) {
  return sha256(canonical(parse(setUuid(receiptJson, ''))));
}

/** The receipt with its new UUID filled in: this exact text is what must be sent. */
function sign(receiptJson) {
  const uuid = generateUuid(receiptJson);
  return { uuid, json: setUuid(receiptJson, uuid) };
}

// ---- 4. QR text -------------------------------------------------------------
function buildQr(receiptJson, portal = 'https://invoicing.eta.gov.eg') {
  const receipt = parse(receiptJson);
  const header = member(receipt, 'header');
  let issued = textOf(member(header, 'dateTimeIssued'));
  if (issued && !issued.endsWith('Z')) issued += 'Z';
  const date = issued ? `/${issued}` : '';
  return `${portal.replace(/\/+$/, '')}/receipts/search/${textOf(member(header, 'uuid'))}/share${date}` +
    `#Total:${textOf(member(receipt, 'totalAmount'))},IssuerRIN:${textOf(member(member(receipt, 'seller'), 'rin'))}`;
}

/** The raw text of each receipt in a {"receipts":[...]} payload (or the text itself if it is one receipt). */
function receiptsOf(payload) {
  const list = member(parse(payload), 'receipts');
  return list ? list.items.map((n) => payload.slice(n.start, n.end)) : [payload.trim()];
}

module.exports = { parse, canonical, setUuid, generateUuid, sign, buildQr, receiptsOf };

if (require.main === module) {
  const file = process.argv[2];
  if (!file) {
    console.error('usage: node eta-uuid.js payload.json');
    process.exit(2);
  }
  const payload = require('node:fs').readFileSync(file, 'utf8').replace(/^\uFEFF/, '').trim();
  for (const receipt of receiptsOf(payload)) {
    const stored = textOf(member(member(parse(receipt), 'header'), 'uuid'));
    const computed = generateUuid(receipt);
    console.log(`stored   ${stored}\ncomputed ${computed}\n${stored === computed ? 'MATCH' : 'DIFFERENT'}`);
    console.log(buildQr(setUuid(receipt, computed)));
  }
}
