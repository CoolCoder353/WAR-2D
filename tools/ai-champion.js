#!/usr/bin/env node
// Champions for tools/ai-tune.js (v0.21.3 §9): a saved <Ai> block of GameConfig.xml that a tuning candidate plays.
// Usage: node tools/ai-champion.js save <name> [config]   (default Assets/Resources/GameConfig.xml)
//        node tools/ai-champion.js list
//        node tools/ai-champion.js merge <name> <config> <out>   (the config with its <Ai> replaced by the champion's)
'use strict';
const fs = require('fs');
const path = require('path');
const ROOT = path.resolve(__dirname, '..');
const DIR = path.join(__dirname, 'ai-champion');
const DEFAULT = path.join(ROOT, 'Assets/Resources/GameConfig.xml');

function aiBlock(text, file) {
  const start = text.indexOf('<Ai>');
  const end = text.indexOf('</Ai>');
  if (start < 0 || end < start) throw new Error(`${file}: no <Ai>…</Ai>`);
  return { start, end: end + '</Ai>'.length, block: text.slice(start, end + '</Ai>'.length) };
}

function save(name, config = DEFAULT) {
  if (!/^[A-Za-z0-9_.-]+$/.test(name)) throw new Error(`bad champion name "${name}"`);
  const { block } = aiBlock(fs.readFileSync(config, 'utf8'), config);
  fs.mkdirSync(DIR, { recursive: true });
  const out = path.join(DIR, `${name}.xml`);
  fs.writeFileSync(out, block + '\n');
  console.log(`saved ${path.relative(ROOT, out)}`);
}

function merge(name, config, out) {
  const champ = fs.readFileSync(path.join(DIR, `${name}.xml`), 'utf8').trim();
  const text = fs.readFileSync(config, 'utf8');
  const { start, end } = aiBlock(text, config);
  fs.writeFileSync(out, text.slice(0, start) + champ + text.slice(end));
}

const [cmd, ...args] = process.argv.slice(2);
if (cmd === 'save') save(args[0], args[1]);
else if (cmd === 'list') for (const f of fs.existsSync(DIR) ? fs.readdirSync(DIR) : []) console.log(f.replace(/\.xml$/, ''));
else if (cmd === 'merge') merge(args[0], args[1], args[2]);
else { console.error('usage: ai-champion.js save <name> [config] | list | merge <name> <config> <out>'); process.exit(2); }
module.exports = { save, merge, aiBlock };
