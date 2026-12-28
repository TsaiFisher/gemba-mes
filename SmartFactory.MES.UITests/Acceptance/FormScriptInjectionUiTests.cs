using System.Text.Json;
using Microsoft.Playwright;
using SmartFactory.MES.UITests.Pages;
using Xunit;

namespace SmartFactory.MES.UITests.Acceptance
{
    /// <summary>
    /// 主檔名稱含程式碼或標籤時，畫面只能當文字顯示（2026-12-26 白箱檢測 F1、F3）。
    ///
    /// <para>12 張表單的「新增一列」用資料組下拉選項。原本由 Razor 把品名、客戶名稱直接寫進 JS 字串：
    /// 反引號字串裡的 <c>${…}</c> 會執行；單引號字串沒有轉義反斜線，代碼以 <c>\</c> 結尾就能讓名稱變成程式碼。
    /// 這段 script 帶 CSP nonce，CSP 擋不住。</para>
    ///
    /// <para>採購表單、聯絡人清單、匯入視窗則是另一種：資料由腳本拼成 HTML 而沒有轉義，名稱裡的標籤會變成真的元素（F3）。</para>
    ///
    /// <para>一致性規則 R42、R49 守寫法，這裡守結果：不執行、不多出元素，而且畫面顯示的就是使用者填的原文。
    /// 資料自備（E2E-XS 與 E2E-$ 開頭），每支測試做完就刪——留著會讓其他測試的下拉多出怪名稱。</para>
    /// </summary>
    [Collection("UI Tests")]
    public class FormScriptInjectionUiTests
    {
        /// <summary>
        /// 一組惡意的代碼與名稱。兩種攻擊分開放：混在同一筆資料裡，反斜線會先讓整段腳本語法錯誤，
        /// 反而看不出反引號那一種有沒有執行。
        /// </summary>
        private sealed record Payload(string Code, string Name)
        {
            public string Text => $"{Code} — {Name}";
        }

        // 反引號字串：${…} 會執行；Razor 也不轉義反引號，用它就能收掉字串、接上自己的程式碼。
        // <img>：確認沒有變成元素（CSP 會擋 onerror，只看有沒有執行不夠）
        private static readonly Payload Template = new("E2E-XS", "${globalThis.__pwn=1}`;globalThis.__pwn=2;`<img data-pwn src=x>\"'");
        // 單引號字串：代碼的反斜線吃掉收尾引號，接在後面的名稱就變成程式碼
        private static readonly Payload Quote = new("E2E-XS\\", ",x:globalThis.__pwn=3},//");

        private const string Uom = "E2E-${__pwn=4}", Tax = "E2E-${__pwn=5}", Ccy = "E2E-${__pwn=6}", Wh = "E2E-${__pwn=7}";
        private const string OtherPlant = "E2E-P2", OtherWh = "E2E-XSW2", OtherLoc = "E2E-XSL2", Machine = "E2E-XSMC";
        /// <summary>這一頁一行只有一個值，逃不出去，但以反斜線結尾會讓整段腳本語法錯誤。</summary>
        private static readonly string MachineName = Template.Name + "\\";

        private readonly UiTestFixture _fixture;
        public FormScriptInjectionUiTests(UiTestFixture fixture) => _fixture = fixture;

        /// <summary>明細列各下拉應該出現的惡意資料：值 → 顯示文字。</summary>
        private static (string Value, string Text) Expected(Payload p, string field) => field switch
        {
            "ProductCode" => (p.Code, p.Text),
            "UomCode" => (Uom, Uom),
            "TaxCode" => (Tax, Tax),
            "CurrencyCode" => (Ccy, Ccy),
            "WhCode" or "FromWhCode" or "ToWhCode" => (Wh, Wh),
            "LocationCode" or "FromLocationCode" or "ToLocationCode" => (p.Code, p.Text),
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
        };

        public static TheoryData<string, string, string, string> Screens => new()
        {
            // 畫面、表單、明細列要檢查的下拉、選項帶的資料（欄位.名稱=值）
            { "/LoanDoc",            "#loanForm",      "ProductCode,UomCode", "" },
            { "/SampleDoc",          "#sampleForm",    "ProductCode,UomCode", "" },
            { "/OutsourceMaterial",  "#outsourceForm", "ProductCode,UomCode", "" },
            { "/ReworkMaterial",     "#reworkForm",    "ProductCode,UomCode", "" },
            { "/ScrapDoc",           "#scrapForm",     "ProductCode,UomCode,WhCode,LocationCode", "" },
            { "/StockAdjustment",    "#adjustForm",    "ProductCode,UomCode,WhCode,LocationCode", "" },
            { "/StockTransfer",      "#transferForm",  "ProductCode,UomCode,FromWhCode,FromLocationCode,ToWhCode,ToLocationCode", "" },
            { "/CrossPlantTransfer", "#xpForm",        "ProductCode,UomCode,FromWhCode,FromLocationCode", "" },
            { "/GoodsShipment",      "#gsForm",        "ProductCode,UomCode,TaxCode", "TaxCode.rate=0.05" },
            { "/InternalOrder",      "#ioForm",        "ProductCode,UomCode", "ProductCode.stockUom=E2E-EA" },
            { "/SalesOrder",         "#soForm",        "ProductCode,UomCode,TaxCode,CurrencyCode",
                                                       "ProductCode.stockUom=E2E-EA,ProductCode.salesUom=E2E-EA,TaxCode.rate=0.05" },
            { "/SalesReturn",        "#grForm",        "ProductCode,UomCode,TaxCode", "TaxCode.rate=0.05" },
            { "/PurchaseRequest",    "#prForm",        "ProductCode,UomCode", "ProductCode.purchaseUom=E2E-EA,ProductCode.stockUom=E2E-EA" },
            { "/PurchaseOrder",      "#poForm",        "ProductCode,UomCode,TaxCode,CurrencyCode", "ProductCode.purchaseUom=E2E-EA,TaxCode.taxRate=0.05" },
            { "/GoodsReceipt",       "#grForm",        "ProductCode,UomCode,TaxCode,CurrencyCode", "ProductCode.purchaseUom=E2E-EA,TaxCode.taxRate=0.05" },
            { "/GoodsReturn",        "#grtForm",       "ProductCode,UomCode,TaxCode,CurrencyCode", "ProductCode.purchaseUom=E2E-EA,TaxCode.taxRate=0.05" },
        };

        /// <summary>這四張的品名前是半形連字號，其他表單是破折號。</summary>
        private static readonly string[] HyphenPaths = { "/PurchaseRequest", "/PurchaseOrder", "/GoodsReceipt", "/GoodsReturn" };

        [UiTheory]
        [MemberData(nameof(Screens))]
        public Task 名稱含範本字串_開單加一列不執行且顯示原文(string path, string form, string fields, string data)
            => AddLineShowsTextAsync(Template, path, form, fields, data);

        [UiTheory]
        [MemberData(nameof(Screens))]
        public Task 代碼以反斜線結尾_開單加一列不執行且顯示原文(string path, string form, string fields, string data)
            => AddLineShowsTextAsync(Quote, path, form, fields, data);

        private Task AddLineShowsTextAsync(Payload p, string path, string form, string fields, string data)
            => WithHostileDataAsync(p, async () =>
            {
                var (page, crud, errors) = await OpenAsync(path, form);
                await AssertNotExecutedAsync(page);
                await AddLineAsync(page, crud, errors);
                await AssertNotExecutedAsync(page);

                foreach (var field in fields.Split(','))
                {
                    var (value, text) = Expected(p, field);
                    if (field == "ProductCode" && HyphenPaths.Contains(path)) text = $"{p.Code} - {p.Name}";
                    Assert.Equal(text, await OptionAsync(page, LastRowSelect(field), value, "o => o.textContent"));
                }
                foreach (var item in data.Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    var (target, value) = (item.Split('=')[0].Split('.'), item.Split('=')[1]);
                    Assert.Equal(value, await OptionAsync(page, LastRowSelect(target[0]), Expected(p, target[0]).Value, $"o => o.dataset.{target[1]}"));
                }
                Assert.Empty(errors);
            });

        [UiTheory]
        [InlineData("/LoanDoc", "#loanForm", "Supplier,Department,Customer")]
        [InlineData("/SampleDoc", "#sampleForm", "Supplier,Customer")]
        public Task 切換往來對象類別_名稱含程式碼也只是文字(string path, string form, string types)
            => WithHostileDataAsync(Quote, async () =>
            {
                var (page, _, errors) = await OpenAsync(path, form);
                foreach (var type in types.Split(','))
                {
                    await page.SelectOptionAsync($"{form} [name='EntityType']", type);
                    await AssertNotExecutedAsync(page);
                    Assert.Equal(Quote.Text, await OptionAsync(page, "#EntityCodeSelect", Quote.Code, "o => o.textContent"));
                }
                Assert.Empty(errors);
            });

        [UiFact]
        public Task 跨廠調撥_換目的廠後倉庫與儲位名稱只是文字()
            => WithHostileDataAsync(Template, async () =>
            {
                var (page, crud, errors) = await OpenAsync("/CrossPlantTransfer", "#xpForm");
                var loaded = page.WaitForResponseAsync(r => r.Url.Contains("/CrossPlantTransfer/GetPlantOptions"));
                await page.SelectOptionAsync("#toPlantSelect", OtherPlant);
                await loaded;
                await AddLineAsync(page, crud, errors);

                var warehouse = $"{OtherWh} — {Template.Name}";
                Assert.Equal(warehouse, await OptionAsync(page, "#hdrToWh", OtherWh, "o => o.textContent"));
                Assert.Equal(warehouse, await OptionAsync(page, LastRowSelect("ToWhCode"), OtherWh, "o => o.textContent"));
                Assert.Equal($"{OtherLoc} — {Template.Name}", await OptionAsync(page, LastRowSelect("ToLocationCode"), OtherLoc, "o => o.textContent"));
                await AssertNotExecutedAsync(page);
                Assert.Empty(errors);
            });

        [UiFact]
        public Task 停機計畫_機台名稱只是文字()
            => WithHostileDataAsync(Template, async () =>
            {
                var (page, _, errors) = await OpenAsync("/PlannedDowntime", "#pdMachine");
                Assert.Equal($"{Machine} — {MachineName}", await OptionAsync(page, "#pdMachine", Machine, "o => o.textContent"));
                await AssertNotExecutedAsync(page);
                Assert.Empty(errors);
            });

        /// <summary>灰箱檢測 B2 的重現：聯絡人名稱裡的標籤原本會變成畫面上真正的元素。</summary>
        [UiFact]
        public Task 往來對象聯絡人_名稱只是文字且編輯帶回原文()
            => WithHostileDataAsync(Template, async () =>
            {
                await SeedFixture.ExecAsync($"""
                    INSERT INTO "CompanyContacts" ("CompanyCode","SeqNo","Role","ContactName") VALUES ({Q(Template.Code)},1,{Q(Template.Name)},{Q(Template.Name)});
                    """);
                var page = await _fixture.NewPageAsync();
                var errors = new List<string>();
                page.PageError += (_, e) => errors.Add(e);
                await _fixture.SignInAsync(page);
                await page.GotoAsync($"{_fixture.BaseUrl}/Company?searched=true&searchTerm={Template.Code}");
                await page.ClickAsync("button[data-url*='/Company/Edit']");
                await page.ClickAsync("#crudPanelBody #contactTab");

                await Assertions.Expect(page.Locator("#contactTable tbody td:nth-child(3)")).ToHaveTextAsync(Template.Name);
                Assert.Equal(Template.Name, await page.TextContentAsync("#contactTable tbody td:nth-child(2)"));
                await AssertNotExecutedAsync(page);

                // 整筆資料以 JSON 放在按鈕的屬性上，讀回來要與原文相同
                await page.ClickAsync("#contactTable [data-action='showContactForm']");
                Assert.Equal(Template.Name, await page.InputValueAsync("#contactForm [name='ContactName']"));
                Assert.Empty(errors);
            });

        /// <summary>匯入視窗把整筆明細以 JSON 放進屬性再讀回：文字含單引號時，原本 JSON 會斷掉、整批匯不進來。</summary>
        [UiFact]
        public Task 進貨單從採購單匯入_單號含引號與標籤_照原文帶入()
            => WithHostileDataAsync(Template, async () =>
            {
                const string poNo = "PO'\"><img data-pwn src=x>";
                var (page, crud, errors) = await OpenAsync("/GoodsReceipt", "#grForm");
                await page.RouteAsync("**/PurchaseOrder/AvailableLines**", r => r.FulfillAsync(new RouteFulfillOptions
                {
                    ContentType = "application/json",
                    Body = JsonSerializer.Serialize(new[] { new { purchaseOrderId = poNo, lineNo = 1, productCode = Template.Code, uomCode = Uom, remainingQty = 5 } }),
                }));
                Assert.True(await crud.SelectFirstOptionAsync("SupplierCode"), "沒有可選的供應商");
                Assert.True(await crud.OpenImportModalAsync("openPoModal", "poImportModal"), "匯入視窗沒有開啟");
                await page.FillAsync("#poImportModal .po-line-qty", "3");
                Assert.Equal(poNo, await page.TextContentAsync("#poImportTbody code"));
                await AssertNotExecutedAsync(page);

                await page.ClickAsync("#poImportModal [data-action='confirmPoImport']");
                await page.WaitForSelectorAsync("#linesTbody tr[data-imported]");
                Assert.Equal(poNo, await page.InputValueAsync("#linesTbody tr:last-child input[name$='.PurchaseOrderId']"));
                Assert.Equal(Template.Code, await page.InputValueAsync("#linesTbody tr:last-child select[name$='.ProductCode']"));
                await AssertNotExecutedAsync(page);
                Assert.Empty(errors);
            });

        /// <summary>儲位選項的可用量標註也經過同一支函式：標籤不能變成 &amp;#x… 之類的實體文字。</summary>
        [UiTheory]
        [InlineData("/ScrapDoc", "#scrapForm", "LocationCode")]
        [InlineData("/StockTransfer", "#transferForm", "FromLocationCode")]
        public async Task 選有庫存的品號後_儲位標註可用量(string path, string form, string locationField)
        {
            await SeedFixture.ResetAsync();
            var (page, crud, errors) = await OpenAsync(path, form);
            await AddLineAsync(page, crud, errors);
            await page.SelectOptionAsync(LastRowSelect("ProductCode"), "E2E-RM01");
            await page.WaitForFunctionAsync(
                "s => [...document.querySelector(s).options].some(o => o.value === 'E2E-LRAW' && o.textContent.includes('('))",
                LastRowSelect(locationField), new PageWaitForFunctionOptions { Timeout = 8_000 });

            var text = await OptionAsync(page, LastRowSelect(locationField), "E2E-LRAW", "o => o.textContent");
            Assert.Matches(@"^E2E-LRAW — E2E 原料儲位 \([^&]+: [\d.]+\)$", text);
            Assert.Empty(errors);
        }

        // ── 輔助 ─────────────────────────────────────────────────────────────

        private static string LastRowSelect(string field) => $"#linesTbody tr:last-child select[name$='.{field}']";

        /// <summary>讀指定下拉裡、值為 <paramref name="value"/> 的選項；沒有這個選項時回 null（斷言會列出期望值）。</summary>
        private static Task<string?> OptionAsync(IPage page, string select, string value, string read)
            => page.EvaluateAsync<string?>(
                $"([s, v]) => {{ const o = [...document.querySelector(s).options].find(x => x.value === v); return o ? ({read})(o) : null; }}",
                new object[] { select, value });

        /// <summary>加一列；加不出來時先回報真正的原因（程式碼執行了、或腳本出錯），不要只剩「逾時」。</summary>
        private static async Task AddLineAsync(IPage page, DocFormPage crud, List<string> errors)
        {
            try { await crud.AddLineAsync(); }
            catch (TimeoutException)
            {
                await AssertNotExecutedAsync(page);
                Assert.Empty(errors);
                throw;
            }
        }

        private static async Task AssertNotExecutedAsync(IPage page)
        {
            Assert.Null(await page.EvaluateAsync<int?>("() => window.__pwn ?? null"));
            Assert.Equal(0, await page.Locator("[data-pwn]").CountAsync());
        }

        private async Task<(IPage Page, DocFormPage Crud, List<string> Errors)> OpenAsync(string path, string ready)
        {
            var page = await _fixture.NewPageAsync();
            var errors = new List<string>();
            page.PageError += (_, e) => errors.Add(e);
            await _fixture.SignInAsync(page);
            var crud = new DocFormPage(page, _fixture.BaseUrl);
            await crud.GotoIndexAsync(path);
            await crud.OpenNewPanelAsync($"button[data-url$='{path}/Create']", ready);
            return (page, crud, errors);
        }

        private static async Task WithHostileDataAsync(Payload p, Func<Task> body)
        {
            await SeedFixture.ExecAsync(CleanupSql + $"""
                INSERT INTO "Uoms" ("UomCode","UomName","DecimalPlaces","IsActive","CreatedAt","UpdatedAt") VALUES ({Q(Uom)},{Q(p.Name)},0,true,now(),now());
                INSERT INTO "Taxes" ("TaxCode","TaxName","TaxRate","IsActive","ApprovalStatus","CreatedAt","UpdatedAt") VALUES ({Q(Tax)},{Q(p.Name)},0.05,true,2,now(),now());
                INSERT INTO "Currencies" ("CurrencyCode","CurrencyName","DecimalPlaces","IsActive","CreatedAt","UpdatedAt") VALUES ({Q(Ccy)},{Q(p.Name)},2,true,now(),now());
                INSERT INTO "Products"
                  ("ProductCode","ProductName","SalesUom","PurchaseUom","StockUom","StockMode","SafetyStock","StandardCost","MrpMode","LeadTimeDays",
                   "UrgentLeadTimeDays","OutsourceQtyPerDay","IsLotControlled","IqcExempt","IsActive","ApprovalStatus","CategoryCode","CreatedAt","UpdatedAt")
                VALUES ({Q(p.Code)},{Q(p.Name)},'E2E-EA','E2E-EA','E2E-EA','M',0,10,'P',1,1,0,false,true,true,0,'E2E-CAT',now(),now());
                INSERT INTO "Companies"
                  ("CompanyCode","CompanyName","IsCustomer","IsSupplier","TaxRate","IsActive","ApprovalStatus","QualificationStatus","CreatedAt","UpdatedAt")
                VALUES ({Q(p.Code)},{Q(p.Name)},true,true,0.05,true,0,0,now(),now());
                INSERT INTO "OrganizationUnits" ("Id","Name","SortOrder","PlantId") VALUES ({Q(p.Code)},{Q(p.Name)},0,'P1');
                INSERT INTO "Warehouses" ("WhCode","WhName","IsMrpWarehouse","IsActive","WarehouseType","PlantId","CreatedAt","UpdatedAt") VALUES
                  ({Q(Wh)},{Q(p.Name)},false,true,0,'P1',now(),now()),
                  ({Q(OtherWh)},{Q(p.Name)},false,true,0,{Q(OtherPlant)},now(),now());
                INSERT INTO "StorageLocations" ("WhCode","LocationCode","LocationName","IsActive") VALUES
                  ({Q(Wh)},{Q(p.Code)},{Q(p.Name)},true),
                  ({Q(OtherWh)},{Q(OtherLoc)},{Q(p.Name)},true);
                INSERT INTO "WorkCenterMachines" ("WorkCenterCode","MachineCode","MachineName","MachineStatus") VALUES ('E2E-WC02',{Q(Machine)},{Q(MachineName)},0);
                """);
            try { await body(); }
            finally { await SeedFixture.ExecAsync(CleanupSql); }
        }

        private static string CleanupSql => $"""
            DELETE FROM "WorkCenterMachines" WHERE "MachineCode"={Q(Machine)};
            DELETE FROM "StorageLocations" WHERE "WhCode" IN ({Q(Wh)},{Q(OtherWh)});
            DELETE FROM "Warehouses" WHERE "WhCode" IN ({Q(Wh)},{Q(OtherWh)});
            DELETE FROM "CompanyContacts" WHERE "CompanyCode" IN ({Q(Template.Code)},{Q(Quote.Code)});
            DELETE FROM "OrganizationUnits" WHERE "Id" IN ({Q(Template.Code)},{Q(Quote.Code)});
            DELETE FROM "Companies" WHERE "CompanyCode" IN ({Q(Template.Code)},{Q(Quote.Code)});
            DELETE FROM "Products" WHERE "ProductCode" IN ({Q(Template.Code)},{Q(Quote.Code)});
            DELETE FROM "Currencies" WHERE "CurrencyCode"={Q(Ccy)};
            DELETE FROM "Taxes" WHERE "TaxCode"={Q(Tax)};
            DELETE FROM "Uoms" WHERE "UomCode"={Q(Uom)};

            """;

        private static string Q(string s) => "'" + s.Replace("'", "''") + "'";
    }
}
