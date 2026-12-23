// Talks to the WebView2 panel through the bridge that the test build adds (Bridge.cs).
//   node cdp.mjs eval <file.js>    evaluate and print the result as JSON
//   node cdp.mjs prompt <answer>   wait for a script dialog and accept it
import { existsSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [mode, arg] = process.argv.slice(2);
const sleep = ms => new Promise(r => setTimeout(r, ms));
const dir = join(process.env.TEMP, 'chronos-smoke');
let n = 0;

async function send(method, params) {
  const base = join(dir, `${process.pid}-${++n}`);
  for (let i = 0; i < 60 && !existsSync(dir); i++) await sleep(500);
  if (!existsSync(dir)) throw new Error('The Chronos panel never started its WebView2');
  writeFileSync(`${base}.tmp`, `${method}\n${JSON.stringify(params)}`);
  renameSync(`${base}.tmp`, `${base}.req`);
  for (let i = 0; i < 150; i++) {
    if (existsSync(`${base}.res`)) {
      const text = readFileSync(`${base}.res`, 'utf8');
      rmSync(`${base}.res`);
      if (text.startsWith('ERROR ')) throw new Error(text);
      return JSON.parse(text);
    }
    await sleep(200);
  }
  rmSync(`${base}.req`, { force: true });
  throw new Error('The panel did not answer');
}

if (mode === 'prompt') {
  for (let i = 0; i < 60; i++) {
    try {
      await send('Page.handleJavaScriptDialog', { accept: true, promptText: arg });
      process.exit(0);
    } catch { await sleep(500); }
  }
  throw new Error('No script dialog appeared');
}

const r = await send('Runtime.evaluate', { expression: readFileSync(arg, 'utf8').replace(/^\uFEFF/, ''), returnByValue: true, awaitPromise: true });
if (r.exceptionDetails) { console.error(JSON.stringify(r.exceptionDetails)); process.exit(1); }
console.log(JSON.stringify(r.result.value ?? null));
