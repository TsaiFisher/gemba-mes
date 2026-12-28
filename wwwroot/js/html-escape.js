// 把資料放進 HTML 之前的轉義，以及由資料組出下拉選項——全站共用這一份（2026-12-28）。
//
// 為什麼要有：明細「新增一列」的下拉選項，原本由 Razor 直接寫進反引號字串：
//     var productOptions = `@foreach(var p in products){ @:<option …>@p.ProductName</option> }`;
// Razor 只做 HTML 編碼，反引號字串裡的 ${…} 照樣會被瀏覽器當程式執行：品名取成 ${…}，別人開單時就會跑，
// 而這段 script 帶 CSP nonce，CSP 擋不住。寫在單引號字串裡也不行，Razor 不轉義反斜線，會吃掉收尾引號。
//
// 現在的寫法（守門是一致性規則 R42）：
//   1. 資料一律 @Json.Serialize(…) 輸出在「程式碼」位置，不放進任何引號裡。
//   2. 要變成 HTML 時才轉義：下拉用 optionsHtml，其他用 escHtml（守門是一致性規則 R49）。
//
//   var uomOptions     = optionsHtml(@Json.Serialize(uoms.Select(u => new { value = u.UomCode })));
//   var productOptions = optionsHtml(@Json.Serialize(products.Select(p => new { value = …, text = … })), { placeholder: '--' });
//   td.innerHTML = `<b>${escHtml(line.productName)}</b>`;
(function () {
    var ENTITIES = { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;', '`': '&#96;' };

    /** 轉成可以放進 HTML 內文或「有加引號」屬性的文字；null／undefined 視為空字串。 */
    window.escHtml = function (value) {
        return String(value == null ? '' : value).replace(/[&<>"'`]/g, function (c) { return ENTITIES[c]; });
    };

    /**
     * 由資料組出 <option> 清單（字串），值與文字都已轉義。
     * @param {Array<{value: *, text: *, data: Object, selected: boolean}>} items
     *        text 省略時顯示 value；data 的鍵用 camelCase（stockUom → data-stock-uom，讀回來是 dataset.stockUom）
     * @param {{placeholder: string}} [options] placeholder 省略＝不加空白選項；給了（含空字串）就排在最前面、值為空
     */
    window.optionsHtml = function (items, options) {
        var placeholder = options ? options.placeholder : null;
        var html = placeholder == null ? '' : '<option value="">' + window.escHtml(placeholder) + '</option>';
        (items || []).forEach(function (item) {
            var data = item.data || {};
            html += '<option value="' + window.escHtml(item.value) + '"';
            Object.keys(data).forEach(function (key) {
                var name = key.replace(/[A-Z]/g, function (c) { return '-' + c.toLowerCase(); });
                html += ' data-' + name + '="' + window.escHtml(data[key]) + '"';
            });
            html += (item.selected ? ' selected' : '') + '>' + window.escHtml(item.text == null ? item.value : item.text) + '</option>';
        });
        return html;
    };

    /**
     * 餵給 timelines-chart 的列名（工作中心、機台）。座標軸把它當文字，滑鼠移上去的提示框卻直接當 HTML，
     * 所以不能先轉義——軸上會出現 &lt;。少了 < 就組不出標籤：換成全形，兩處看起來一樣。
     * @param {Array<{group: string, data: Array<{label: string}>}>} groups 直接改在原物件上
     */
    window.ganttNames = function (groups) {
        var plain = function (name) { return String(name == null ? '' : name).replace(/</g, '＜'); };
        groups.forEach(function (g) {
            g.group = plain(g.group);
            g.data.forEach(function (row) { row.label = plain(row.label); });
        });
        return groups;
    };
})();
