// Talks to the WebView2 panel through the DevTools protocol.
//   node cdp.mjs eval <file.js>    evaluate and print the result as JSON
//   node cdp.mjs prompt <answer>   wait for a script dialog and accept it
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

const [mode, arg] = process.argv.slice(2);
const sleep = ms => new Promise(r => setTimeout(r, ms));

async function findPage() {
  let seen = '';
  for (let i = 0; i < 40; i++) {
    try {
      // Port 0 makes this browser process choose a free port and write it to its own data
      // folder. A fixed one would be taken by the WebView2 panels of Visual Studio itself.
      const portFile = join(process.env.TEMP, 'ChronosHistoryVS_WebView2', 'EBWebView', 'DevToolsActivePort');
      const port = readFileSync(portFile, 'utf8').split('\n')[0].trim();
      const targets = await (await fetch(`http://127.0.0.1:${port}/json`)).json();
      const page = targets.find(t => t.url.includes('history.html'));
      if (page) return page;
      seen = `port ${port}, pages: ${targets.map(t => t.url).join(' ')}`;
    } catch (e) { seen = e.message; }
    await sleep(500);
  }
  throw new Error(`The Chronos WebView2 page was not found (${seen})`);
}

const ws = new WebSocket((await findPage()).webSocketDebuggerUrl);
await new Promise((ok, fail) => { ws.onopen = ok; ws.onerror = fail; });
let id = 0;
const pending = new Map();
let onEvent = () => { };
ws.onmessage = e => {
  const m = JSON.parse(e.data);
  if (m.id) pending.get(m.id)?.(m);
  else onEvent(m);
};
const send = (method, params = {}) => new Promise(ok => { pending.set(++id, ok); ws.send(JSON.stringify({ id, method, params })); });
setTimeout(() => { console.error('timeout'); process.exit(1); }, 60000);

if (mode === 'prompt') {
  onEvent = async m => {
    if (m.method !== 'Page.javascriptDialogOpening') return;
    await send('Page.handleJavaScriptDialog', { accept: true, promptText: arg });
    console.log(m.params.message);
    process.exit(0);
  };
  await send('Page.enable');
  console.error('listening');
} else {
  const r = await send('Runtime.evaluate', { expression: readFileSync(arg, 'utf8'), returnByValue: true, awaitPromise: true });
  if (r.result.exceptionDetails) { console.error(JSON.stringify(r.result.exceptionDetails)); process.exit(1); }
  console.log(JSON.stringify(r.result.result.value ?? null));
  process.exit(0);
}
