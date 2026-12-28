'use strict';

/**
 * 一致性規則 R49：放進 HTML 的資料一律經 html-escape.js 的 escHtml（下拉用 optionsHtml）。
 *
 * 2026-12-26 白箱檢測 F3：212 處把主檔名稱、掃到的條碼、伺服器訊息直接接進 innerHTML。
 * 當時各頁自己寫了 20 份轉義函式，其中 4 份漏了引號；沒寫的頁面就沒有轉義。
 *
 * 規則（判斷方式見 support/html-output-scan.js）：
 *   - 欄位是不是數字、代碼有沒有限制格式都不用判斷：來自資料的值一律包 escHtml。
 *   - 不用包的是程式自己算得出來的：索引、常數、數字與日期格式化、資源字串、已組好的 HTML 片段。
 *   - 不可自己再寫一份轉義函式：掃描只認共用的那一份。
 *   - 沒有 baseline：違規當場改掉。
 */

const fs = require('fs');
const path = require('path');
const { REPO, scanRepo, scanSource } = require('./support/html-output-scan.js');

const flagged = (code, options) => scanSource(code, options).map(v => v.code);

describe('掃描判斷', () => {
    test.each([
        ['欄位', 'el.innerHTML = `<td>${row.name}</td>`;', ['row.name']],
        ['有預設值的欄位', "el.innerHTML = `<td>${row.name || '—'}</td>`;", ["row.name || '—'"]],
        ['數字欄位也算：型別由伺服器決定', 'el.innerHTML = `<td>${row.qty}</td>`;', ['row.qty']],
        ['字串相加', "var h = '<td>' + row.name + '</td>';", ['row.name']],
        ['條件兩邊都要看', "var h = `<td>${ok ? '是' : row.reason}</td>`;", ["ok ? '是' : row.reason"]],
        ['沒有標籤的值直接寫進 innerHTML', 'el.innerHTML = result.message;', ['result.message']],
        ['insertAdjacentHTML', "el.insertAdjacentHTML('beforeend', msg.text);", ['msg.text']],
        ['先放進變數', 'const name = row.name; el.innerHTML = `<b>${name}</b>`;', ['name']],
        ['變數後來才被改成資料', "let s = ''; s = row.name; el.innerHTML = `<b>${s}</b>`;", ['s']],
        ['一段一段接上去', "let h = '<ul>'; h += row.name; el.innerHTML = h;", ['row.name']],
        ['push 再 join', 'const a = []; a.push(row.name); el.innerHTML = a.join();', ['a.join()']],
        ['map 出來的文字', "el.innerHTML = rows.map(r => r.name).join(', ');", ["rows.map(r => r.name).join(', ')"]],
        ['同檔函式回傳資料', 'function f(r) { return r.name; } el.innerHTML = `<b>${f(x)}</b>`;', ['f(x)']],
        ['函式參數，呼叫端傳資料', 'function f(s) { el.innerHTML = `<b>${s}</b>`; } f(row.name);', ['s']],
        ['函式參數，看不到誰會呼叫', 'function f(s) { el.innerHTML = `<b>${s}</b>`; } window.go = f;', ['s']],
        ['序列化不是轉義', "el.innerHTML = `<i data-row='${JSON.stringify(row)}'></i>`;", ['JSON.stringify(row)']],
        ['自己取代引號不算轉義', "el.innerHTML = `<i>${row.name.replace(/</g, '')}</i>`;", ["row.name.replace(/</g, '')"]],
        ['自己寫的 escHtml 不算數', 'function escHtml(s) { return String(s).trim(); } el.innerHTML = `<i>${escHtml(row.name)}</i>`;', ['escHtml(row.name)']],
        ['資源字串帶資料', "el.innerHTML = `<i>${tf('k', row.name)}</i>`;", ["tf('k', row.name)"]],
        ['只包漏掉的那段，不重複轉義', "el.innerHTML = `<i>${escHtml(a.x) + a.y}</i>`;", ['a.y']],
        ['屬性沒加引號，轉義也擋不住', 'el.innerHTML = `<option value=${escHtml(row.code)}>`;', ['escHtml(row.code)']],
        ['網址開頭由資料決定（javascript:）', 'el.innerHTML = `<a href="${escHtml(row.url) + row.tail}">x</a>`;', ['row.tail', 'escHtml(row.url) + row.tail']],
    ])('要抓：%s', (_, code, expected) => expect(flagged(code).sort()).toEqual([...expected].sort()));

    test.each([
        ['共用的 escHtml 與 optionsHtml', 'el.innerHTML = `<b title="${escHtml(r.a)}">${escHtml(r.b)}</b>${optionsHtml(list)}`;'],
        ['索引與迴圈變數', "for (let i = 0; i < 3; i++) h += `<b id=\"c${i}\">${i + 1}</b>`; rows.forEach((r, n) => { h += `<i>${n}</i>`; });"],
        ['數字與日期格式化', "h = `<b>${r.qty.toFixed(2)} ${Number(r.x)} ${Math.round(r.y)} ${r.a - r.b} ${rows.length} ${new Date(r.at).toLocaleString()}</b>`;"],
        ['比較結果與常數分支', "h = `<option${r.code === cur ? ' selected' : ''}>${r.on ? '是' : '否'}</option>`;"],
        ['程式內的對照表', "const CLS = { A: 'bg-success', B: { cls: 'x' } }; h = `<b class=\"${CLS[r.s] || 'bg-secondary'}\">${CLS.B.cls}</b>`;"],
        ['已組好的片段', "const badge = r.late ? `<i>${escHtml(r.why)}</i>` : ''; h = `<td>${badge}</td>`;"],
        ['回傳 HTML 的函式', "function cell(v) { return '<td>' + escHtml(v) + '</td>'; } h = `<tr>${rows.map(r => cell(r.name)).join('')}</tr>`;"],
        ['固定參數的函式', "function w(n) { return `<i class=\"w-${n}\"></i>`; } h = `<b>${w(1)}${w('x')}</b>`;"],
        ['資源字串', "h = `<b>${t('k')}${tf('k', escHtml(r.a))}${window.i18n.t('LoadFailed')}</b>`;"],
        ['消毒過的 HTML', 'el.innerHTML = DOMPurify.sanitize(result.html);'],
        ['伺服器回傳的整頁片段', "fetch(u).then(r => r.text()).then(html => { el.innerHTML = html; }); async function f() { el.innerHTML = (await r.text()).trim(); }"],
        ['按鈕文字存起來再放回去', "btn.dataset.originalHtml = btn.innerHTML; btn.innerHTML = btn.dataset.originalHtml || btn.innerHTML;"],
        ['不是 HTML 的字串', 'el.textContent = `${row.name} / ${row.code}`; const url = `/api/${row.code}`;'],
    ])('不用抓：%s', (_, code) => expect(flagged(code)).toEqual([]));

    test('甘特圖套件的列名要先過 ganttNames；別的 .data(…) 不管', () => {
        expect(flagged('TimelinesChart()(el).data(rows).zoomX(z); chart.data(ganttNames(rows));')).toEqual(['rows']);
        expect(flagged('d3.select(el).data(rows);')).toEqual([]);
    });

    test('共用腳本的函式：同檔呼叫端安全不代表別的檔案也安全', () => {
        const code = 'function show(s) { el.innerHTML = `<b>${s}</b>`; } show(1);';
        expect(flagged(code)).toEqual([]);
        expect(flagged(code, { rel: 'wwwroot/js/shared.js' })).toEqual(['s']);
    });

    test('共用腳本的函式依這次傳進去的值判斷', () => {
        const shared = ["function label(key, arg) { return arg === undefined ? key : key + arg; }"];
        expect(flagged("h = `<b>${label('A')}</b>`;", { shared })).toEqual([]);
        expect(flagged("h = `<b>${label('A', row.name)}</b>`;", { shared })).toEqual(["label('A', row.name)"]);
    });

    test('Razor：資源字串不用包，模型的值要包；行號以整份檔案計', () => {
        const view = body => `<p>@Model.Name</p>\n<script nonce="@(X as string)">\n${body}\n</script>`;
        const scan = body => scanSource(view(body), { rel: 'x.cshtml' }).map(v => [v.line, v.code]);
        expect(scan('h = `<b>${@(Json.Serialize(SL["A"].Value))} @Localizer["B"]</b>`;')).toEqual([]);
        expect(scan('var u = "@Url.Action("Edit", new { id = 1 })"; h = `<b>${@Json.Serialize(Model.Name)}</b>`;'))
            .toEqual([[3, '@Json.Serialize(Model.Name)']]);
        expect(scan('@if (Model.On) { <text>\nh = `<b>${row.name}</b>`;\n</text> }')).toEqual([[4, 'row.name']]);
    });
});

describe('全專案', () => {
    const result = scanRepo();

    const pages = (function list(dir) {
        return fs.readdirSync(dir, { withFileTypes: true }).flatMap(e => e.isDirectory() ? list(path.join(dir, e.name))
            : e.name.endsWith('.html') ? [path.join(dir, e.name)] : []);
    })(path.join(REPO, 'wwwroot', 'mobile')).map(file => ({
        name: path.relative(REPO, file).split(path.sep).join('/'),
        scripts: [...fs.readFileSync(file, 'utf-8').matchAll(/<script src="([^"]+)"/g)].map(m => m[1]),
    }));

    test('掃描範圍沒有縮水，每一支都剖析得了', () => {
        // 目錄搬動或過濾條件寫錯時，下面會變成零筆而安靜地全綠（2026-12-28 為 114 段、12 支、37 支）
        expect(result.counts.views).toBeGreaterThanOrEqual(90);
        expect(result.counts.desktop).toBeGreaterThanOrEqual(10);
        expect(result.counts.mobile).toBeGreaterThanOrEqual(30);
        expect(result.unparsed).toEqual([]);
    });

    test('放進 HTML 的資料都有轉義', () => {
        expect(result.violations.map(v => `${v.file}:${v.line}: ${v.code} — ${v.why}。資料用 escHtml(…) 包起來，寫法見 wwwroot/js/html-escape.js`)).toEqual([]);
    });

    test('手機頁：腳本用到共用轉義函式，就要先載入 html-escape.js', () => {
        expect(pages.length).toBeGreaterThanOrEqual(25);
        const uses = url => {
            const file = path.join(REPO, 'wwwroot', url);
            return !url.endsWith('html-escape.js') && fs.existsSync(file) && /\b(?:escHtml|optionsHtml)\(/.test(fs.readFileSync(file, 'utf-8'));
        };
        const missing = pages.filter(p => {
            const first = p.scripts.findIndex(uses);
            const helper = p.scripts.indexOf('/js/html-escape.js');
            return first >= 0 && (helper < 0 || helper > first);
        });
        expect(missing.map(p => p.name)).toEqual([]);
        expect(pages.filter(p => p.scripts.some(uses)).length).toBeGreaterThanOrEqual(20);
    });
});
