// Optional smoke test: Node.js, Playwright and local Chrome. No server/network.
const { chromium } = require('playwright');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
(async () => {
  const browser = await chromium.launch({ channel: 'chrome', headless: true });
  try {
    for (const width of [1280, 360]) {
      const p = await browser.newPage({ viewport: { width, height: 800 } });
      p.setDefaultTimeout(4000);
      const errors = [];
      p.on('pageerror', e => errors.push(e.message));
      await p.route('**/*', route => route.abort());
      await p.setContent(fs.readFileSync(path.join(__dirname, '../src/config.html'), 'utf8'));
      await p.evaluate(() => {
        const canvas = document.createElement('canvas');
        const image = canvas.toDataURL('image/jpeg').split(',')[1];
        let run = null;
        window.ApiClient = {
          ajax: async ({url}) => {
            run = {State:url.endsWith('/Cancel')?'Cancelled':'Running', Seen:0, Added:0, Updated:0};
          },
          getUrl: url => url,
          getPluginConfiguration: async () => ({ Country:'DE', ExpiryDays:30 }),
          getJSON: async url => {
            if (url.endsWith('Sync')) return { Run:run, Completed:3, Total:18 };
            if (url.endsWith('Status')) return { Films:25, Categories:1, Licensed:25, Expiring:1 };
            if (url.includes('Poster/')) return { Image:image };
            const query = new URLSearchParams(url.split('?')[1]);
            const page = Number(query.get('page'));
            const n = query.has('search') ? 0 : query.has('genre') ? 1 : 25;
            return { Page:page, Pages:n===25?2:1, Total:n, Genres:['Drama'], Country:'DE', Days:30,
              Items:Array.from({ length:page===2?1:Math.min(n,24) }, (_,i) => ({
                Title:'Film ' + i, Id:i+1, HasPoster:true, Year:2001, Fsk:0, Genres:['Drama'],
                Stars:['Clara'], Offers:['avod'], License:'active', Description:'<b>Text</b>' })) };
          }
        };
        document.querySelector('#netzkinoConfig').dispatchEvent(new Event('pageshow'));
      });
      const cards = p.locator('#nkGrid button');
      await p.click('#nkSync');
      await p.getByText('Kategorien: 3 / 18').waitFor();
      await p.click('#nkStop');
      await p.getByText(/Abgebrochen/).waitFor();
      await cards.first().locator('img').waitFor();
      assert.equal(await cards.count(),24);
      await cards.first().click();
      assert.ok(await p.locator('#nkDetail').isVisible());
      assert.equal(await p.locator('#nkInfo p').textContent(),'<b>Text</b>');
      await p.keyboard.press('Escape');
      await p.click('#nkNext');
      await p.waitForFunction(() => document.querySelector('#nkPosition').textContent === '2 / 2');
      assert.equal(await cards.count(),1);
      await p.click('#nkToggle');
      await p.selectOption('#nkGenre','Drama');
      await p.waitForFunction(() => document.querySelector('#nkCount').textContent.startsWith('1 Film'));
      await p.fill('[name=search]', 'xyz');
      await p.getByText(/Keine Treffer/).waitFor();
      await p.click('button[type=reset]');
      await p.waitForFunction(() => document.querySelectorAll('#nkGrid button').length===24);
      assert.ok(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      assert.deepEqual(errors,[]);
      console.log(width, 'OK');
      await p.close();
    }
  } finally { await browser.close(); }
})().catch(err => { console.error(err); process.exitCode = 1; });
