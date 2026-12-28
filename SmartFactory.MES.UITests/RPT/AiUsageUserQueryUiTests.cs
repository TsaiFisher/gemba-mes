using Microsoft.Playwright;
using Xunit;

namespace SmartFactory.MES.UITests.RPT
{
    /// <summary>
    /// AI 用量統計（B6 第 6 步）的「指定使用者查詢」卡片：系統管理員選一位使用者送出，
    /// 明細出現在卡片裡，而且每次查詢都留一筆稽核紀錄。
    ///
    /// <para><b>為什麼要補瀏覽器層</b>：這張卡片的送出完全靠頁面腳本——攔下 submit、
    /// <c>fetch</c> POST（帶防偽 token）、把回來的 partial 經 DOMPurify 塞進 <c>#userQueryResult</c>。
    /// 整合測試直接 POST 端點，驗不到這一段。實作時就踩過一次：select2 下拉加了 <c>required</c>，
    /// 原生 select 被藏起來，瀏覽器的必填檢查無聲擋下送出，按了沒有任何反應。</para>
    ///
    /// <para>稽核筆數一律比前後差，不寫絕對值：共用測試庫裡可能已有別的查詢紀錄。</para>
    /// </summary>
    [Collection("UI Tests")]
    public class AiUsageUserQueryUiTests
    {
        private const string Feature = "UIT.B6.UserQuery";
        private const string AuditType = "AiUsage.UserQuery";

        private readonly UiTestFixture _fixture;
        public AiUsageUserQueryUiTests(UiTestFixture fixture) => _fixture = fixture;

        private static Task CleanAsync() =>
            SeedFixture.ExecAsync($"""DELETE FROM "InferenceUsageRecords" WHERE "Feature"='{Feature}';""");

        private static async Task<long> AuditCountAsync() =>
            await SeedFixture.ScalarAsync<long>($"""SELECT count(*) FROM "AuditLogs" WHERE "EntityType"='{AuditType}'""");

        private async Task<(IPage Page, List<string> Errors)> OpenAsync()
        {
            var page = await _fixture.NewPageAsync();
            await _fixture.SignInAsync(page);
            var errors = new List<string>();
            page.PageError += (_, e) => errors.Add(e);
            await page.GotoAsync($"{_fixture.BaseUrl}/AiUsage", new() { WaitUntil = WaitUntilState.NetworkIdle });
            await Assertions.Expect(page.Locator("#userQuery")).ToBeVisibleAsync();
            return (page, errors);
        }

        [UiFact]
        public async Task 選一位使用者送出_明細出現在卡片裡並留一筆稽核()
        {
            var adminId = await SeedFixture.ScalarAsync<string>(
                $"""SELECT "Id" FROM "AspNetUsers" WHERE "UserName"='{_fixture.AdminUserName}'""");
            Assert.False(string.IsNullOrEmpty(adminId));

            await CleanAsync();
            // 一筆一小時前的推論紀錄，落在預設期間內；只鋪必填欄位加上使用者
            await SeedFixture.ExecAsync($"""
                INSERT INTO "InferenceUsageRecords"
                  ("StartedAt","PlantId","UserId","Feature","Stage","Lane","Host","Model","Outcome","Incomplete","WaitMs","SlotMs")
                VALUES (now() - interval '1 hour','P1','{adminId}','{Feature}','Chat','Interactive',
                        'http://127.0.0.1:9','gemma3:4b','Completed',false,120,3400);
                """);
            var before = await AuditCountAsync();
            try
            {
                var (page, errors) = await OpenAsync();
                // select2 的原生 select 是隱藏的；照 select2 選取後做的事：寫值並觸發 change
                await page.EvaluateAsync("""
                    id => { $('#userQuerySel').val(id).trigger('change'); }
                    """, adminId);

                await page.ClickAsync("#userQueryBtn");
                var result = page.Locator("#userQueryResult #userRecordsResult");
                await Assertions.Expect(result).ToBeVisibleAsync(new() { Timeout = 10_000 });
                await Assertions.Expect(result.Locator("[data-field='target']")).ToHaveTextAsync(_fixture.AdminUserName);
                await Assertions.Expect(result.Locator("#userRecordsTable")).ToContainTextAsync(Feature);
                Assert.True(int.Parse(await result.GetAttributeAsync("data-total") ?? "0") >= 1);

                Assert.Equal(before + 1, await AuditCountAsync());
                var changes = await SeedFixture.ScalarAsync<string>(
                    $"""SELECT "Changes" FROM "AuditLogs" WHERE "EntityType"='{AuditType}' ORDER BY "Timestamp" DESC LIMIT 1""");
                Assert.Contains(adminId!, changes);
                Assert.Empty(errors);
            }
            finally { await CleanAsync(); }
        }

        [UiFact]
        public async Task 沒選使用者就送出_卡片內提示且不留稽核()
        {
            var before = await AuditCountAsync();
            var (page, errors) = await OpenAsync();

            await page.ClickAsync("#userQueryBtn");
            await Assertions.Expect(page.Locator("#userQueryResult .alert-warning")).ToBeVisibleAsync();
            Assert.Equal(0, await page.Locator("#userRecordsResult").CountAsync());
            Assert.Equal(before, await AuditCountAsync());
            Assert.Empty(errors);
        }
    }
}
