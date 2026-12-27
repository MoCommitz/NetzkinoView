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
      p.setDefaultTimeout(8000);
      const errors = [];
      p.on('pageerror', e => errors.push(e.message));
      await p.route('**/*', route => route.request().url()==='https://test.invalid/' ?
        route.fulfill({contentType:'text/html',body:'<html></html>'}) : route.abort());
      await p.goto('https://test.invalid/');
      await p.setContent(fs.readFileSync(path.join(__dirname, '../src/config.html'), 'utf8'));
      await p.evaluate(() => {
        const canvas = document.createElement('canvas');
        const image = canvas.toDataURL('image/jpeg').split(',')[1];
        let run = null;
        let job = null;
        const entries = new Map();
        let label = '';
        let library = {Completed:null,Exact:0,Possible:0,Unchecked:25,Scanned:0};
        let config = { Country:'DE', ExpiryDays:30, EnableImdb:false };
        let state = 'Idle';
        window.ApiClient = {
          ajax: async ({url,data}) => {
            if (url.includes('/Lists/Favorite/')) return;
            if (url.endsWith('Lists/Category/42')) { label = JSON.parse(data); return; }
            if (url.endsWith('/Lists/tt0100762/title')) {
              const entry = entries.get('tt0100762');
              entry.Title = 'Testfilm';
              entry.Year = 1989;
              return { Title:entry.Title, Year:entry.Year };
            }
            if (url.includes('/Lists/')) {
              const [Imdb,mode] = url.split('/').slice(-2);
              if (mode === 'remove') entries.delete(Imdb);
              else entries.set(Imdb,{Imdb,Auto:mode==='auto',Status:'Wartet',Title:Imdb === 'tt0100762' ? null : 'Film 0'});
              return;
            }
            if (url.endsWith('/ImportLink') && JSON.parse(data) === 'https://www.netzkino.de/details/ice-storm')
              return {Id:1,Title:'Ice Storm',Genres:[],Stars:[],Offers:[]};
            if (url.includes('/Downloads/')) {
              if (url.endsWith('/Film/2')) job = {Id:'job',Title:'Film 1',State:'Running',Bytes:1048576,
                FilmId:2,Step:2,Started:new Date(),ActiveMs:65000,StepMs:10000,Hashed:1048576,Events:[{Time:new Date(),Step:2,Text:'Download und SHA-256'}],Total:10485760,Speed:1048576,Seconds:9};
              else if (url.endsWith('/pause')) job.State = 'Paused';
              else if (url.endsWith('/resume')) job.State = 'Running';
              else if (url.endsWith('/cancel')) job.State = 'Cancelled';
              else if (url.endsWith('/index')) { job.State = 'Done'; window.phase = {}; }
              else throw new Error('Invalid download operation');
              return;
            }
            if (url.endsWith('Library')) {
              library = {Completed:'2026-12-25T10:00:00Z',Exact:1,Possible:1,Unchecked:0,Scanned:40};
              return library;
            }
            if (url.includes('/Imdb')) {
              state = url.endsWith('/Cancel') ? 'Cancelled' : 'Ratings';
              return;
            }
            run = {State:url.endsWith('/Cancel')?'Cancelled':'Running', Seen:0, Added:0, Updated:0};
          },
          getUrl: url => url,
          getPluginConfiguration: async () => ({...config}),
          updatePluginConfiguration: async (_, settings) => { config = settings; },
          getJSON: async url => {
            if (url.endsWith('Lists')) return {Items:[...entries.values()],Categories:[{Id:42,Label:label,Count:4}]};
            if (url.endsWith('Downloads/Info')) return {Version:'0.8.0.0',FreeBytes:1073741824};
            if (url.includes('Downloads/Size/')) return {Bytes:10485760};
            if (url.endsWith('Downloads/Targets')) return [{Key:'test',Label:'Filme'}];
            if (url.includes('Downloads/Eligibility/')) return {Allowed:config.ConfirmDownloadRights && url.endsWith('/2'),Reason:'Keine bestätigte Freigabe.'};
            if (url.endsWith('Downloads') || url.endsWith('Downloads?log=false')) return job ? [{...job,...window.phase},...(window.extraJobs || [])] : [];
            if (url.endsWith('Library')) return {Running:false,Data:library};
            if (url.endsWith('Imdb')) return { State:state, Percent:7, Data:{Titles:25, Rated:24, Completed:null} };
            if (url.endsWith('Sync')) return { Run:run, Completed:3, Total:18 };
            if (url.endsWith('Status')) return { Films:25, Categories:1, Licensed:25, Expiring:1 };
            if (url.includes('Poster/')) return { Image:url.endsWith('/2') ? 'broken' : image };
            const query = new URLSearchParams(url.split('?')[1]);
            window.lastQuery = query;
            const page = Number(query.get('page'));
            const n = query.has('search') ? 0 : query.has('genre') ? 1 : 25;
            return { Page:page, Pages:n===25?2:1, Total:n, Genres:['Drama'], Country:'DE', Days:30,
              Items:Array.from({ length:page===2?1:Math.min(n,24) }, (_,i) => ({
                Title:'Film ' + i, Imdb:'tt10000'+i, Id:i+1, HasPoster:true, Year:2001, Fsk:0, Genres:['Drama'],
                LibraryMatch:library.Completed ? ['exact','possible'][i] || 'none' : 'unchecked',
                ...(config.EnableImdb && !i ? {Rating:7.8, Votes:12345, Minutes:102, OriginalTitle:'Original'} : {}),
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
      await cards.first().getByText('Kein Cover').waitFor({state:'detached'});
      await cards.nth(1).getByText('Kein Cover').waitFor();
      await cards.nth(1).locator('img').waitFor({state:'detached'});
      assert.equal(await cards.count(),24);
      await p.click('#nkCompare');
      await p.getByText(/1 vorhanden · 1 unsicher/).waitFor();
      await cards.first().getByText('✓ In Jellyfin').waitFor();
      await cards.nth(1).getByText('Titel + Jahr?').waitFor();
      assert.equal(await p.locator('#nkImdbPanel').isVisible(),false);
      await p.click('#nkTabAdmin');
      assert.equal(await p.inputValue('#nkIndexMinutes'),'30');
      await p.fill('#nkIndexMinutes','45');
      await p.selectOption('#nkCategoryId','42');
      await p.fill('#nkCategoryName','Klassiker');
      await p.click('#nkCategoryEdit button');
      await p.getByText('Kategoriename gespeichert.').waitFor();
      await p.click('#nkLight');
      assert.equal(await p.inputValue('#nkLimit'),'20');
      await p.selectOption('#nkTarget','test');
      assert.equal(await p.isChecked('#nkConfirmDownloadRights'),false);
      await p.check('#nkConfirmDownloadRights');
      assert.equal(await p.isChecked('#nkVerifySha'),false);
      await p.check('#nkVerifySha');
      await p.check('#nkEnableImdb');
      await p.click('#nkSettings button[type=submit]');
      await p.getByText('Einstellungen gespeichert.').waitFor();
      assert.equal(await p.evaluate(async () => (await ApiClient.getPluginConfiguration()).LibraryIntervalMinutes),45);
      assert.equal(await p.evaluate(async () => (await ApiClient.getPluginConfiguration()).LimitKiB),2441);
      assert.equal(await p.evaluate(async () => (await ApiClient.getPluginConfiguration()).VerifyDownloadSha256),true);
      assert.equal(await p.locator('[name=sort]').inputValue(),'votes');
      await p.click('#nkImdbStart');
      await p.getByText(/Bewertungen · 7 %/).waitFor();
      await p.click('#nkImdbCancel');
      await p.locator('#nkImdbStatus').getByText(/Abgebrochen/).waitFor();
      await p.click('#nkTabSearch');
      await cards.first().getByText(/7,8.*12\.345 Stimmen/).waitFor();
      await cards.first().click();
      await p.locator('#nkInfo img').waitFor();
      await p.locator('#nkInfo').getByText('Kein Cover').waitFor({state:'detached'});
      await p.getByText('♡ Als Favorit speichern').click();
      await p.getByText('♥ Favorit entfernen').waitFor();
      await p.locator('#nkInfo').getByText('Download abonnieren',{exact:true}).click();
      await p.locator('#nkInfo').getByText('Abo entfernen',{exact:true}).waitFor();
      assert.ok(await p.locator('#nkDetail').isVisible());
      assert.equal(await p.locator('#nkInfo p:not(.nk-muted)').textContent(),'<b>Text</b>');
      assert.match(await p.locator('#nkInfo').textContent(),/102 min/);
      assert.match(await p.locator('#nkInfo').textContent(),/gleiche IMDb-ID/);
      await p.getByText('Keine bestätigte Freigabe.').waitFor();
      assert.equal(await p.getByText('In Zielbibliothek herunterladen').count(),0);
      await p.keyboard.press('Escape');
      await cards.nth(1).click();
      await p.getByText('Dateigröße prüfen').click();
      await p.getByText('10 MiB',{exact:true}).waitFor();
      await p.getByText('In Zielbibliothek herunterladen').click();
      await p.getByText('2/6 · Download mit SHA-256').waitFor();
      const percent = p.locator('#nkJobs .nk-progress strong');
      assert.equal(await percent.innerText(),'10 %');
      await p.evaluate(() => { window.phase = {VerificationSkipped:true,Hashed:0}; });
      await p.locator('#nkJobs').getByText('2/6 · Download',{exact:true}).waitFor();
      assert.equal(await percent.innerText(),'10 %');
      await p.getByText(/Aktiv: 00:01:0\d · Schritt: 00:00:1\d/).waitFor();
      await p.getByText(/Restzeit im Schritt ca. 00:00:09/).waitFor();
      await p.getByText(/1 GiB frei/).waitFor();
      await p.locator('#nkJobs').getByText(/8,39 Mbit\/s/).waitFor();
      await p.evaluate(() => {
        window.phase.Title = 'Die Kinder des Monsieur Mathieu';
        window.extraJobs = [
          {Id:'paused',Title:'Sharknado',State:'Paused',Step:2,Bytes:5242880,Total:10485760,VerificationSkipped:true},
          {Id:'waiting',Title:'Time to Kill',State:'Queued',Bytes:0},
          {Id:'failed',Title:'Ein ungewöhnlich langer Filmtitel mit mehreren Teilen',State:'Failed',
            Step:4,Bytes:10485760,Total:10485760,Hashed:10485760,Digest:'A'.repeat(64),Message:'Datei prüfen.'}
        ];
      });
      await p.locator('#nkJobs article[data-state=Failed]').waitFor();
      assert.ok(await p.locator('#nkJobs article').evaluateAll(cards => cards.length===4 && cards.every((card,i) =>
        parseFloat(getComputedStyle(card).borderTopWidth)>0 && card.scrollWidth<=card.clientWidth &&
        (!i || card.getBoundingClientRect().top > cards[i-1].getBoundingClientRect().bottom))));
      if (process.env.NK_PREVIEW) {
        const theme = await p.addStyleTag({content:'body{background:#14171c;color:#eee;font:16px Arial,sans-serif}'});
        await p.locator('#nkJobs').screenshot({path:'artifacts/downloads-'+width+'.png'});
        await theme.evaluate(s => s.remove());
      }
      await p.evaluate(() => { window.extraJobs = []; });
      await p.evaluate(() => { window.phase = {Step:3,Speed:0,Bytes:10485760}; });
      await p.locator('#nkJobs').getByText('3/6 · Medienprüfung').waitFor();
      assert.equal(await p.locator('#nkJobs progress').getAttribute('value'),null);
      assert.equal(await percent.count(),0);
      assert.equal(await p.getByText(/Restzeit im Schritt/).count(),0);
      assert.equal(await p.locator('#nkJobs .nk-steps li').count(),6);
      await p.evaluate(() => { window.phase = {Step:4,Speed:0,Bytes:10485760,Hashed:5242880,Seconds:125}; });
      await p.getByText(/Restzeit im Schritt ca. 00:02:05/).waitFor();
      await p.locator('#nkJobs').getByText('4/6 · Datei mit Download vergleichen').waitFor();
      assert.equal(await percent.innerText(),'50 %');
      assert.equal(await p.locator('#nkJobs progress').evaluate(b => b.position),0.5);
      assert.ok(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      await p.evaluate(() => { window.phase = {}; });
      await p.getByText('Pausieren',{exact:true}).click();
      await p.getByText('Fortsetzen',{exact:true}).click();
      await p.locator('#nkJobs').getByText('Abbrechen',{exact:true}).click();
      await p.getByText('Verlauf · 0 abgeschlossen · 1 abgebrochen').waitFor();
      assert.equal(await p.locator('#nkArchive').evaluate(d => d.open),false);
      await p.click('#nkHistoryTitle');
      await p.locator('#nkHistory').getByText(/Abgebrochen/).waitFor();
      await p.evaluate(() => { window.phase = {State:'IndexPending',Step:6}; });
      await p.locator('#nkPending').getByText('Bibliotheksscan neu starten').click();
      await p.locator('#nkHistory').getByText(/Abgeschlossen/).waitFor();
      assert.equal(await p.locator('#nkPendingSection').isVisible(),false);
      await p.click('#nkTabAbout');
      await p.getByText('NetzkinoView 0.8.0.0').waitFor();
      await p.locator('#nkLog').getByText(/2\/6 · Download/).waitFor();
      await p.keyboard.press('ArrowRight');
      await cards.nth(1).getByText('Abgeschlossen').waitFor();
      await p.click('#nkTabLists');
      await p.fill('#nkWatchId','https://www.imdb.com/title/tt0100762/?ref_=sample');
      await p.click('#nkWatchForm button');
      const saved = p.locator('#nkEntries article').filter({hasText:'tt0100762'});
      await saved.getByText(/Testfilm · 1989/).waitFor();
      await saved.getByText(/Abo aktiv/).waitFor();
      await saved.getByText('Abo entfernen').click();
      await saved.waitFor({state:'detached'});
      await p.click('#nkTabSearch');
      await p.click('#nkNextBottom');
      await p.waitForFunction(() => document.querySelector('#nkPositionBottom').textContent === '2 / 2');
      assert.equal(await p.isDisabled('#nkNextBottom'),true);
      await p.click('#nkPrevBottom');
      await p.waitForFunction(() => document.querySelector('#nkPosition').textContent === '1 / 2');
      await p.click('#nkNext');
      await p.waitForFunction(() => document.querySelector('#nkPosition').textContent === '2 / 2');
      assert.equal(await cards.count(),1);
      await p.click('#nkToggle');
      await p.selectOption('[name=sort]','popular');
      await p.fill('[name=minPopularity]','6.5');
      await p.waitForFunction(() => window.lastQuery.get('sort') === 'popular' && window.lastQuery.get('minPopularity') === '6.5');
      await p.selectOption('#nkCategory','42');
      await p.waitForFunction(() => window.lastQuery.get('category') === '42');
      await p.click('#nkSaveFilters');
      await p.selectOption('#nkCategory','');
      await p.click('#nkLoadFilters');
      assert.equal(await p.inputValue('#nkCategory'),'42');
      await p.selectOption('[name=library]', 'hide');
      await p.waitForFunction(() => window.lastQuery.get('library') === 'hide');
      await p.fill('[name=minVotes]', '10000');
      await p.fill('[name=minRating]', '7.5');
      await p.selectOption('[name=sort]', 'rating');
      await p.waitForFunction(() => window.lastQuery.get('sort') === 'rating' &&
        window.lastQuery.get('minVotes') === '10000' && window.lastQuery.get('minRating') === '7.5');
      await p.selectOption('#nkGenre','Drama');
      await p.waitForFunction(() => document.querySelector('#nkCount').textContent.startsWith('1 Film'));
      await p.fill('[name=search]', 'xyz');
      await p.getByText(/Keine Treffer/).waitFor();
      await p.fill('#nkLink','https://www.netzkino.de/details/ice-storm');
      await p.click('#nkAddLink');
      await p.locator('#nkDetail #nkHeading').getByText('Ice Storm').or(p.getByRole('heading',{name:'Ice Storm'})).first().waitFor();
      await p.keyboard.press('Escape');
      await p.click('button[type=reset]');
      await p.waitForFunction(() => document.querySelectorAll('#nkGrid button').length===24);
      assert.ok(await p.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
      assert.deepEqual(errors,[]);
      console.log(width, 'OK');
      await p.close();
    }
  } finally { await browser.close(); }
})().catch(err => { console.error(err); process.exitCode = 1; });
