using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Playwright;
using Xunit;

namespace SmartFactory.MES.UITests.Mobile
{
    /// <summary>
    /// 手機各頁收到含標籤的資料時，只能當文字顯示（2026-12-26 白箱檢測 F3）。
    ///
    /// <para>品名、單號、批號、儲位都是人打得進去的，也可能是掃到的條碼。手機頁把它們拼成 HTML，
    /// 沒有轉義的話，資料裡的標籤會變成真的按鈕，使用者一點就以自己的身分送出請求（CSP 擋不住 data-action）。</para>
    ///
    /// <para>一致性規則 R49 守寫法，這裡守結果：假資料的<b>每一個文字欄位</b>都帶標籤與引號，斷言畫面沒有多出任何元素或屬性，
    /// 而且每一個欄位都照原文看得到（證明那一段真的畫到了，不是整頁空白所以沒事）。
    /// 做法同 <see cref="MobilePageScriptSmokeTests"/>：<c>/api/**</c> 全換假資料、不登入、不碰資料庫。</para>
    /// </summary>
    public class MobileHostileTextTests : IAsyncLifetime
    {
        /// <summary>一個文字欄位的值。欄位名放最前面，斷言失敗時看得出是哪一欄；一律小寫，因為有些頁面會轉大小寫。</summary>
        private static string T(string field) => field + Markup;
        private const string Markup = "<img data-pwn src=x>\" data-pwn=\"'";

        /// <summary>伺服器退回（400）。</summary>
        private sealed record Reject(object Body);

        /// <param name="Page">網址路徑（可帶參數）。</param>
        /// <param name="Api">端點 → 回應內容；結尾 * 是前綴比對。沒列到的端點回空清單。</param>
        /// <param name="Act">載入後要做的操作；null＝載入就會顯示。</param>
        /// <param name="Typed">操作時掃描或輸入的欄位名（不在端點回應裡，但一樣要照原文看得到）。</param>
        private sealed record Case(string Page, Dictionary<string, object> Api, Func<IPage, Task>? Act = null, string? Typed = null);

        private static readonly object NotFound = new();
        private static object Ok(object data) => new { success = true, data };

        private static readonly Dictionary<string, Case> Cases = new()
        {
            ["首頁_功能格與廠別角色"] = new("/mobile/home.html", new()
            {
                ["/api/mobile/plants/current"] = new { plantId = T("plantid"), name = T("plantname"), nameEn = T("plantname") },
                ["/api/mobile/roles"] = new { currentRoleId = "r1", roles = new[] { new { id = "r1", name = T("rolename"), nameEn = T("rolename") } } },
                ["/api/mobile/modules"] = new { modules = new[] { new { moduleKey = T("modulekey"), iconClass = T("iconclass"), displayName = T("displayname") } } },
            }),
            ["首頁_待同步清單"] = new("/mobile/home.html", new()
            {
                ["/api/test/rejected"] = new Reject(new { error = new { message = T("rejectreason") } }),
            }, async p =>
            {
                await p.EvaluateAsync("""
                    async label => {
                        await offlineQueue.enqueue({ url: '/api/test/rejected', method: 'POST', body: {}, priority: 1, label });
                        await offlineQueue.flush();
                        await renderQueueList();
                    }
                    """, T("queuelabel"));
            }, Typed: "queuelabel"),

            // ── 倉庫 ──
            ["上架"] = new("/mobile/inv/putaway.html", new()
            {
                ["/api/warehouse/pending-inbound"] = new[] { new { docNo = T("docno"), typeCode = T("typecode"), productCode = T("productcode"), stockUomCode = T("uom"), pending = 5, lineNo = 1 } },
            }, p => p.ClickAsync("[data-action='selectItem']")),
            ["下架"] = new("/mobile/inv/pick.html", new()
            {
                ["/api/warehouse/pending-outbound"] = new[] { new { docNo = T("docno"), typeCode = T("typecode"), productCode = T("productcode"), stockUomCode = T("uom"), pending = 5, lineNo = 1 } },
                ["/api/warehouse/stock/*"] = new[] { new { locationCode = T("location"), lotNo = T("lot"), qtyOnHand = 5, qtyAvailable = 5 } },
            }, async p =>
            {
                await p.ClickAsync("[data-action='selectItem']");
                await p.WaitForSelectorAsync("[data-action='selectLocation']");
            }),
            ["進料檢驗"] = new("/mobile/inv/iqc.html", new()
            {
                ["/api/mobile/inv/iqc/pending"] = Ok(new[] { new { goodsReceiptId = T("receipt"), typeCode = T("typecode"), productCode = T("productcode"), uomCode = T("uom"), vlLabel = T("vllabel"), qty = 5, lineNo = 1 } }),
            }, p => p.ClickAsync("[data-action='selectItem']")),
            ["庫存查詢_品號"] = new("/mobile/inv/stock.html", new()
            {
                ["/api/warehouse/container-unit/*"] = NotFound,
                ["/api/warehouse/stock/*"] = new[] { new { locationCode = T("location"), whCode = T("warehouse"), lotNo = T("lot"), qtyOnHand = 5 } },
                ["/api/warehouse/product/*"] = new { stockUom = T("uom") },
            }, p => QueryStockAsync(p)),
            ["庫存查詢_箱號"] = new("/mobile/inv/stock.html", new()
            {
                ["/api/warehouse/container-unit/*"] = new { containerUnitId = T("box"), productCode = T("productcode"), lotNo = T("lot"), locations = new[] { new { locationCode = T("location"), whCode = T("warehouse"), qty = 5 } } },
                ["/api/warehouse/product/*"] = new { stockUom = T("uom") },
            }, p => QueryStockAsync(p)),
            ["庫存查詢_儲位"] = new("/mobile/inv/stock.html", new()
            {
                ["/api/warehouse/stock-by-location/*"] = new[] { new { productCode = T("productcode"), productName = T("productname"), lotNo = T("lot"), uomCode = T("uom"), qtyOnHand = 5 } },
            }, async p =>
            {
                await p.ClickAsync("label[for='modeLocation']");
                await QueryStockAsync(p);
            }),
            ["盤點_清冊與部分失敗"] = new("/mobile/inv/stockcount.html", new()
            {
                ["/api/mobile/inv/count/sheets"] = Ok(new[] { new { sheetId = T("sheet"), pendingCount = 1, totalCount = 1 } }),
                ["/api/mobile/inv/count/sheet*"] = Ok(new[] { new { itemId = "I1", productCode = T("productcode"), whCode = T("warehouse"), locationCode = T("location"), lotNo = T("lot"), bookQty = 5 } }),
                ["/api/mobile/inv/count/first-count"] = new { success = true, message = T("resultmessage"), data = new[] { new { success = false, itemId = T("itemid"), message = T("linemessage") } } },
            }, async p =>
            {
                await p.SelectOptionAsync("#sheetSelect", T("sheet"));
                await p.ClickAsync("#btnSubmitSheet");
                await p.WaitForSelectorAsync("#resultCard:not(.u-display-none)");
            }),
            ["盤點_自由盤點"] = new("/mobile/inv/stockcount.html", new()
            {
                ["/api/warehouse/container-unit/*"] = NotFound,
                ["/api/warehouse/location/*"] = new { locationCode = T("location"), whCode = T("warehouse"), whName = T("warehousename") },
                ["/api/warehouse/stock-by-location/*"] = new[] { new { productCode = T("productcode"), productName = T("productname"), lotNo = T("lot"), uomCode = T("uom"), qtyOnHand = 5 } },
            }, async p =>
            {
                await p.ClickAsync("[data-mode='free']");
                await p.FillAsync("#locInput", "A-01");
                await p.ClickAsync("[data-action='loadLocation']");
                await p.ClickAsync("#btnAddCart");
            }),
            ["盤點_複盤"] = new("/mobile/inv/stockcount.html", new()
            {
                ["/api/mobile/inv/count/recount-pending"] = Ok(new[] { new { itemId = "I1", productCode = T("productcode"), whCode = T("warehouse"), locationCode = T("location"), lotNo = T("lot"), bookQty = 5, firstCountQty = 4 } }),
            }, p => p.ClickAsync("[data-mode='recount']")),
            ["工單發退料"] = new("/mobile/inv/issue.html", new()
            {
                ["/api/mobile/material/slips"] = Ok(new[] { new { slipId = T("slip"), category = T("category"), sourceDocId = T("source"), targetSupplierCode = T("supplier"), lineCount = 1 } }),
                ["/api/mobile/material/slips/*"] = Ok(new
                {
                    slipId = T("slip"), category = T("category"), sourceDocId = T("source"), targetSupplierCode = T("supplier"), isReturn = false,
                    lines = new[]
                    {
                        new
                        {
                            lineNo = 1, productCode = T("productcode"), uomCode = T("uom"), qty = 5, stagedLocation = T("staged"),
                            stock = new[] { new { whCode = T("warehouse"), locationCode = T("location"), lotNo = T("lot"), qtyAvailable = 9 } },
                        },
                    },
                }),
                ["/api/warehouse/container-unit/*"] = new { containerUnitId = T("box"), productCode = T("productcode"), lotNo = T("boxlot"), locations = new[] { new { whCode = "W1", locationCode = T("boxlocation"), qty = 5 } } },
            }, async p =>
            {
                await p.ClickAsync("[data-action='openSlip']");
                await p.FillAsync("input[data-action-change='onBoxInput']", "BX-1");
                await p.PressAsync("input[data-action-change='onBoxInput']", "Tab");
                await p.WaitForSelectorAsync("[data-box-info]");
            }),
            ["備料作業"] = new("/mobile/inv/staging.html", new()
            {
                ["/api/mobile/material/staging"] = Ok(new[] { new { stagingId = T("staging"), status = T("status"), sourceId = T("source"), stagingWhCode = T("stagingwh"), stagingLocationCode = T("stagingloc"), lineCount = 1 } }),
                ["/api/mobile/material/staging/*"] = Ok(new
                {
                    stagingId = T("staging"), status = "Confirmed", sourceId = T("source"), stagingWhCode = T("stagingwh"), stagingLocationCode = T("stagingloc"),
                    lines = new[]
                    {
                        new { lineNo = 1, productCode = T("productcode"), uomCode = T("uom"), requiredQty = 5, stock = new[] { new { whCode = T("warehouse"), locationCode = T("location"), lotNo = T("lot"), qtyAvailable = 9 } } },
                    },
                }),
            }, async p =>
            {
                await p.ClickAsync("[data-action='openOrder']");
                await p.WaitForSelectorAsync(".stock-chip");
            }),
            ["委外收料"] = new("/mobile/inv/outsource-receive.html", new()
            {
                ["/api/mobile/material/outsource-receipts/approved"] = Ok(new[] { new { outsourceReceiptId = T("receipt"), outsourcePurchaseOrderId = T("approvedorder"), supplierCode = T("approvedsupplier") } }),
                ["/api/mobile/material/outsource-orders"] = Ok(new[] { new { outsourcePurchaseOrderId = T("order"), supplierCode = T("supplier"), supplierName = T("suppliername"), expectedDeliveryDate = T("duedate"), remainingQty = 5 } }),
                ["/api/mobile/material/outsource-orders/*"] = Ok(new
                {
                    outsourcePurchaseOrderId = T("order"), supplierCode = T("supplier"), supplierName = T("suppliername"), requiresLocation = true, inspectAtReceipt = true, isOperation = false,
                    lines = new[] { new { lineNo = 1, productCode = T("productcode"), uomCode = T("uom"), orderedQty = 5, receivedQty = 0, draftQty = 0, remainingQty = 5 } },
                }),
            }, async p =>
            {
                await p.ClickAsync("[data-action='openOpo']");
                await p.WaitForSelectorAsync("#lineRows .mat-line");
                // 掃到的儲位條碼也是外來文字
                await p.EvaluateAsync("code => { scanTarget = '1'; applyScan(code); }", T("scannedlocation"));
            }, Typed: "scannedlocation"),
            ["批號追溯_同批號多品號"] = new("/mobile/inv/lot-trace.html?code=L1", new()
            {
                ["/api/mobile/inv/lot-trace"] = Ok(new { candidates = new[] { new { productCode = T("productcode"), productName = T("productname") } }, more = false }),
            }),
            ["批號追溯_結果"] = new("/mobile/inv/lot-trace.html?code=L1", new()
            {
                ["/api/mobile/inv/lot-trace"] = Ok(new
                {
                    start = new { productCode = T("startproduct"), productName = T("startname"), lotNo = T("startlot"), plantId = T("startplant"), containerId = T("startbox"), uom = T("startuom"), supplierLots = new[] { T("supplierlot") } },
                    sources = new object[]
                    {
                        new { kind = "Supplier", relation = "PartnerInflow", partnerCode = T("partner"), partnerName = T("partnername"), docNos = new[] { T("docno") }, qty = 5 },
                        new
                        {
                            kind = "WorkOrder", relation = "WorkOrderOutput", workOrderId = T("workorder"), qty = 5,
                            inputs = new[] { new { kind = "Lot", productCode = T("inputproduct"), productName = T("inputname"), lotNo = T("inputlot"), uom = T("inputuom"), qty = 5 } },
                        },
                        new { kind = "OtherPlant", relation = "CrossPlant", productCode = T("otherproduct"), productName = T("othername"), qty = 5 },
                        new { kind = "Lot", relation = "LotChange", productCode = T("lotproduct"), productName = T("lotname"), lotNo = T("sourcelot"), plantId = T("sourceplant"), qty = 5 },
                    },
                    unlinkedInQty = 1, beforeTraceStartQty = 1, forwardTruncated = false,
                    recall = new { customers = 0, shipmentDocs = 0, inStockLocations = 0, inStockLots = 0, inProcessWorkOrders = 0, departed = 0, other = 0 },
                    desktopBackwardUrl = "/LotTrace", desktopForwardUrl = "/LotTrace",
                }),
            }),

            // ── 生產 ──
            ["派工清單"] = new("/mobile/mfg/list.html", new() { ["/api/mobile/dispatches"] = Ok(new[] { Dispatch() }) }),
            ["首件檢查"] = new("/mobile/mfg/fpi.html", new() { ["/api/mobile/dispatches"] = Ok(new[] { Dispatch(showStatus: false) }) }),
            ["製程巡檢"] = new("/mobile/mfg/ipqc.html", new() { ["/api/mobile/dispatches"] = Ok(new[] { Dispatch(showStatus: false) }) }),
            ["上工"] = new("/mobile/mfg/sessions.html?dispatchId=D1", new()
            {
                ["/api/mobile/dispatches"] = Ok(new[] { Dispatch() }),
                ["/api/mobile/dispatches/D1/staging"] = Ok(new
                {
                    orders = new[] { new { stagingId = T("staging"), status = T("stagingstatus"), stagingWhCode = T("stagingwh") } },
                    pending = new[] { new { productCode = T("productcode"), uomCode = T("uom"), requiredQty = 5 } },
                }),
            }),
            ["報工_掃容器與退回原因"] = new("/mobile/mfg/reports.html?dispatchId=D1&sessionId=S1", new()
            {
                ["/api/mobile/dispatches"] = Ok(new[] { new { dispatchId = "D1", workOrderId = T("workorder"), operationSeq = 10, quantity = 100, qtyDone = 10 } }),
                ["/api/mobile/code-entries"] = Ok(new[] { new { code = T("reasoncode"), nameZh = T("reasonname"), nameEn = T("reasonname") } }),
                ["/api/mobile/reports"] = new Reject(new { error = new { message = T("rejectreason") } }),
            }, async p =>
            {
                await p.WaitForSelectorAsync("#progressInfo .progress");
                await p.FillAsync("#qtyNg", "1");
                await p.EvaluateAsync("() => document.activeElement.blur()");
                await p.Keyboard.TypeAsync(T("container"));   // 掃描槍＝很快打完一串字再按 Enter
                await p.Keyboard.PressAsync("Enter");
                await p.WaitForSelectorAsync("#containerScanArea .bi-check-circle-fill");
                await p.ClickAsync("#btnSubmit");
                await p.WaitForSelectorAsync("#toast-container .toast");
            }, Typed: "container"),
            ["報工_本頁紀錄"] = new("/mobile/mfg/reports.html?dispatchId=D1&sessionId=S1", new() { ["/api/mobile/reports"] = Ok(new { boxWarning = T("boxwarning") }) }, async p =>
            {
                await p.FillAsync("#qtyOk", "1");
                await p.EvaluateAsync("code => applyContainer(code)", T("container"));
                await p.ClickAsync("#btnSubmit");
                await p.WaitForSelectorAsync("#historyList .history-item");
            }, Typed: "container"),
            ["量測紀錄"] = new($"/mobile/mfg/ipqc-process.html?dispatchId=D1&workOrderId={Uri.EscapeDataString(T("workorder"))}&machineCode={Uri.EscapeDataString(T("machine"))}&operationSeq={Uri.EscapeDataString(T("sequence"))}", new()
            {
                ["/api/mobile/inv/ipqc/spec"] = Ok(new { verificationLevel = 4, sampleSize = 5, items = new[] { new { seqNo = 1, specItemId = T("specitem"), itemName = T("itemname"), uomCode = T("uom"), lowerSpec = 1, targetValue = 2, upperSpec = 3 } } }),
            }),
            ["排程"] = new("/mobile/mfg/schedule.html", new()
            {
                ["/api/mobile/schedule"] = Ok(new[] { new { group = T("workcenter"), data = new[] { new { label = T("machine"), data = new[] { new { wo = T("workorder"), st = T("status"), wh = 60, qty = 5, done = 1, timeRange = new[] { "2026-12-28T08:00:00Z", "2026-12-28T09:00:00Z" } } } } } } }),
            }),
            ["排程查詢"] = new("/mobile/mfg/schedule-query.html", new()
            {
                ["/api/mfg/work-centers"] = new[] { new { workCenterCode = T("workcenter"), workCenterName = T("workcentername") } },
                ["/api/mobile/schedule-query"] = Ok(new[]
                {
                    new
                    {
                        workOrderId = T("workorder"), batchId = T("batch"), productCode = T("productcode"), operationSeq = 10, operationName = T("operation"), machineCode = T("machine"),
                        status = T("status"), toolingCode = T("tooling"), qty = 5, done = 1, scheduledStart = "2026-12-28T08:00:00Z", scheduledEnd = "2026-12-28T09:00:00Z",
                    },
                }),
            }, p => p.ClickAsync("[data-action='doSearch']")),
            ["產前準備"] = new("/mobile/mfg/preparation.html", new()
            {
                ["/api/mfg/preparation"] = new { rows = new[] { new { machineCode = T("machine"), workOrderId = T("workorder"), operationSeq = 10, operationName = T("operation"), toolingCode = T("tooling"), qty = 5, setupMin = 5, materialCount = 0 } } },
            }),
            ["領料申請"] = new("/mobile/mfg/requisition.html?dispatchId=D1", new()
            {
                ["/api/mobile/material/dispatches/D1/materials"] = Ok(new
                {
                    workOrderId = T("workorder"), isOutsource = false,
                    materials = new[] { new { productCode = T("productcode"), issueMethod = T("issuemethod"), uomCode = T("uom"), requiredQty = 5, issuedQty = 0, returnedQty = 0, requestableQty = 5, returnableQty = 0 } },
                }),
            }),
            ["機台狀態"] = new("/mobile/mfg/machine-status.html?machine=M1", new()
            {
                ["/api/mobile/machines/*"] = Ok(new { machineCode = T("machine"), machineName = T("machinename"), workCenterCode = T("workcenter"), status = T("status") }),
            }),

            // ── 簽核 ──
            ["待我簽核"] = new("/mobile/approval/list.html", new()
            {
                ["/api/mobile/approval/pending"] = new { items = new[] { new { id = "R1", documentTypeLabel = T("doctype"), documentId = T("docno"), requester = T("requester"), createdAt = "2026-12-28T08:00:00Z", canDecideOnMobile = true } } },
                ["/api/mobile/approval/R1/summary"] = new
                {
                    supported = true, documentId = T("docno"), plantId = T("plant"), currencyCode = T("currency"), amountLocal = 5, totalLineCount = 1,
                    rows = new[] { new { label = T("rowlabel"), value = T("rowvalue") } },
                    lines = new[] { new { description = T("description"), uomCode = T("uom"), qty = 5, amount = 5 } },
                },
            }, async p =>
            {
                await p.ClickAsync("[data-action='reviewApproval']");
                await p.WaitForSelectorAsync("#reviewModal.show");
            }),
        };

        /// <summary>沒有列進 <see cref="Cases"/> 的頁，以及理由。</summary>
        private static readonly Dictionary<string, string> NoText = new()
        {
            ["/mobile/index.html"] = "登入頁，沒有資料",
            ["/mobile/offline.html"] = "連不上時的說明頁，沒有資料",
            ["/mobile/inv/list.html"] = "只顯示筆數（數字）",
            ["/mobile/workorderexecution/list.html"] = "只轉址到派工清單",
        };

        private static object Dispatch(bool showStatus = true) => new
        {
            dispatchId = "D1", workOrderId = T("workorder"), machineCode = T("machine"), status = showStatus ? T("status") : "InProgress",
            operationSeq = 10, quantity = 100, qtyDone = 10,
        };

        private static async Task QueryStockAsync(IPage p)
        {
            await p.FillAsync("#productInput", "X1");
            await p.ClickAsync("[data-action='queryStock']");
            await p.WaitForSelectorAsync("#resultSection:not(.u-display-none)");
        }

        private static readonly string FakeUserJson = JsonSerializer.Serialize(new
        {
            id = "smoke-user", name = "smoke", displayName = T("username"), activeRoleId = "r1", plantId = "P1", roles = new[] { "Admin" },
        });

        private IPlaywright _playwright = null!;
        private IBrowser _browser = null!;
        private string _baseUrl = null!;

        public async Task InitializeAsync()
        {
            var config = new ConfigurationBuilder()
                .SetBasePath(Directory.GetCurrentDirectory())
                .AddJsonFile("appsettings.test.json", optional: true)
                .Build();
            _baseUrl = (Environment.GetEnvironmentVariable("BaseUrl") ?? config["BaseUrl"] ?? "http://localhost:5110").TrimEnd('/');
            _playwright = await Playwright.CreateAsync();
            _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        }

        public async Task DisposeAsync()
        {
            await _browser.DisposeAsync();
            _playwright.Dispose();
        }

        public static IEnumerable<object[]> CaseNames() => Cases.Keys.Select(k => new object[] { k });

        [Fact]
        public void 每一頁都有涵蓋或註明沒有資料()
        {
            var covered = Cases.Values.Select(c => c.Page.Split('?')[0]).Concat(NoText.Keys).Distinct().OrderBy(p => p, StringComparer.Ordinal);
            Assert.Equal(MobilePageScriptSmokeTests.MobilePages().Select(r => (string)r[0]), covered);
        }

        [UiTheory]
        [MemberData(nameof(CaseNames))]
        public async Task 資料含標籤_只顯示文字(string name)
        {
            var c = Cases[name];
            await using var context = await _browser.NewContextAsync(new BrowserNewContextOptions
            {
                IgnoreHTTPSErrors = true,
                ServiceWorkers = ServiceWorkerPolicy.Block,   // SW 發出的請求不經過 RouteAsync，會打到真後端
            });
            await context.RouteAsync("**/api/**", route => AnswerAsync(route, c.Api));
            await MobileFakeApi.IgnoreTelemetryAsync(context);

            var page = await context.NewPageAsync();
            var errors = new List<string>();
            page.PageError += (_, e) => errors.Add(e);
            page.Dialog += (_, d) => d.AcceptAsync();
            await page.GotoAsync(_baseUrl + c.Page, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle, Timeout = 30_000 });
            try { if (c.Act != null) await c.Act(page); }
            catch (Exception e) when (e is TimeoutException or PlaywrightException)
            {
                Assert.Fail($"{name}：操作沒有完成。頁面錯誤：{string.Join(" | ", errors)}\n{e.Message}");
            }

            var sent = string.Join('\n', Regex.Unescape(JsonSerializer.Serialize(c.Api.Values.Select(v => v is Reject r ? r.Body : v))),
                Uri.UnescapeDataString(c.Page), c.Typed == null ? "" : T(c.Typed));
            var fields = Regex.Matches(sent, "(\\w+)<img").Select(m => T(m.Groups[1].Value)).Distinct().ToArray();
            Assert.NotEmpty(fields);
            var missing = await MissingAsync(page, fields);
            Assert.True(missing.Length == 0, $"{name}：這些欄位沒有照原文顯示：{string.Join("、", missing.Select(m => m.Replace(Markup, "")))}。頁面錯誤：{string.Join(" | ", errors)}");
            Assert.Equal(0, await page.Locator("[data-pwn]").CountAsync());
            Assert.Empty(errors);
        }

        /// <summary>哪些文字一直沒在畫面上出現過（內文、屬性、輸入框的值）。資料可能晚一點才畫、訊息幾秒後會消失，所以邊等邊剔除，最多五秒。</summary>
        private static async Task<string[]> MissingAsync(IPage page, string[] texts)
        {
            var missing = texts;
            for (var i = 0; i < 50 && missing.Length > 0; i++)
            {
                if (i > 0) await Task.Delay(100);
                missing = await page.EvaluateAsync<string[]>("""
                    texts => {
                        const shown = [document.body.textContent];
                        document.querySelectorAll('body *').forEach(e => {
                            for (const a of e.attributes) shown.push(a.value);
                            if (typeof e.value === 'string') shown.push(e.value);
                        });
                        const all = shown.join('\n').toLowerCase();
                        return texts.filter(x => !all.includes(x));
                    }
                    """, missing);
            }
            return missing;
        }

        private static Task AnswerAsync(IRoute route, Dictionary<string, object> api)
        {
            var path = new Uri(route.Request.Url).AbsolutePath;
            if (path == "/api/mobile/auth/me") return JsonAsync(route, 200, FakeUserJson);

            var reply = api.TryGetValue(path, out var exact) ? exact
                : api.Where(kv => kv.Key.EndsWith('*') && path.StartsWith(kv.Key[..^1], StringComparison.Ordinal))
                     .OrderByDescending(kv => kv.Key.Length).Select(kv => kv.Value).FirstOrDefault()
                  ?? new { success = true, data = Array.Empty<object>() };
            if (ReferenceEquals(reply, NotFound)) return JsonAsync(route, 404, "{}");
            return reply is Reject r ? JsonAsync(route, 400, JsonSerializer.Serialize(r.Body)) : JsonAsync(route, 200, JsonSerializer.Serialize(reply));
        }

        private static Task JsonAsync(IRoute route, int status, string body)
            => route.FulfillAsync(new RouteFulfillOptions { Status = status, ContentType = "application/json", Body = body });
    }
}
