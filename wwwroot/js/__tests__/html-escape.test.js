/**
 * @jest-environment jsdom
 */
'use strict';

/**
 * html-escape.js（2026-12-28，白箱檢測 F1）
 *
 * 單據明細的下拉選項由資料組成：代碼與名稱是使用者填的，沒有字元限制。
 * 守的是：放進 innerHTML 之後，內容只能是文字——不多出元素、不逃出屬性，讀回來和原值一模一樣。
 */

require('../html-escape.js');

const HOSTILE = [
    '${globalThis.__pwn=1}',
    '`+(globalThis.__pwn=2)+`',
    'C9\\',
    `"'><img src=x data-pwn onerror="globalThis.__pwn=3">`,
    '</option></select><b data-pwn>x</b>',
    'A&amp;B &lt;',
];

function render(html) {
    document.body.innerHTML = `<select id="s">${html}</select>`;
    return [...document.querySelectorAll('#s option')];
}

test.each(HOSTILE)('optionsHtml：值與文字原樣讀得回來，不多出元素（%s）', text => {
    const options = render(window.optionsHtml([{ value: text, text: `X — ${text}`, data: { stockUom: text } }]));
    expect(options).toHaveLength(1);
    expect(options[0].getAttribute('value')).toBe(text);
    expect(options[0].textContent).toBe(`X — ${text}`);
    expect(options[0].dataset.stockUom).toBe(text);
    expect(document.querySelector('[data-pwn]')).toBeNull();
    expect(globalThis.__pwn).toBeUndefined();
});

test.each(HOSTILE)('escHtml：放進內文與加引號的屬性都只是文字（%s）', text => {
    document.body.innerHTML = `<p title="${window.escHtml(text)}" lang='${window.escHtml(text)}'>${window.escHtml(text)}</p>`;
    const p = document.querySelector('p');
    expect(document.body.children).toHaveLength(1);
    expect(p.children).toHaveLength(0);
    expect([p.textContent, p.title, p.lang]).toEqual([text, text, text]);
});

// 單看「讀回來一樣」測不出漏了 > 或反引號（瀏覽器會容錯），所以六個字元逐一釘住
test('escHtml：六個特殊字元都轉成實體', () => {
    expect(window.escHtml('&<>"\'`')).toBe('&amp;&lt;&gt;&quot;&#39;&#96;');
});

test('escHtml：null／undefined 是空字串，0 與 false 照樣顯示', () => {
    expect([null, undefined, 0, false].map(window.escHtml)).toEqual(['', '', '0', 'false']);
});

test('optionsHtml：省略 placeholder 就沒有空白選項；空字串與文字都會排在最前面、值為空', () => {
    const items = [{ value: 'PC' }];
    expect(render(window.optionsHtml(items)).map(o => o.value)).toEqual(['PC']);
    expect(render(window.optionsHtml(items, { placeholder: '' })).map(o => [o.value, o.textContent])).toEqual([['', ''], ['PC', 'PC']]);
    expect(render(window.optionsHtml(items, { placeholder: '-- <b>請選擇</b> --' }))[0].textContent).toBe('-- <b>請選擇</b> --');
});

test('optionsHtml：selected 只套在指定的那一筆；data 的 null 是空字串；沒有資料時不出錯', () => {
    render(window.optionsHtml([{ value: 'A', data: { rate: 0.05 } }, { value: 'B', selected: true, data: { rate: null } }]));
    const select = document.getElementById('s');
    expect(select.value).toBe('B');
    expect([...select.options].map(o => o.dataset.rate)).toEqual(['0.05', '']);
    expect(window.optionsHtml([])).toBe('');
    expect(window.optionsHtml(null, { placeholder: '' })).toBe('<option value=""></option>');
});

test('ganttNames：列名裡的標記組不出標籤，一般名稱不變', () => {
    const rows = window.ganttNames([{ group: 'WC-1 <img src=x data-pwn>', data: [{ label: 'M-1 & 2（計畫）' }, { label: null }] }]);
    // 圖表套件的提示框：innerHTML = 名稱
    document.body.innerHTML = rows[0].group;
    expect(document.querySelector('[data-pwn]')).toBeNull();
    expect(document.body.textContent).toBe('WC-1 ＜img src=x data-pwn>');
    expect(rows[0].data.map(r => r.label)).toEqual(['M-1 & 2（計畫）', '']);
});
