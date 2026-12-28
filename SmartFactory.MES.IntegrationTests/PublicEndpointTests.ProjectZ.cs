namespace SmartFactory.MES.IntegrationTests
{
    public partial class PublicEndpointTests
    {
        static partial void AddLocal(Dictionary<string, string> endpoints)
        {
            const string mobile = "轉到該模組的手機列表頁；手機頁是靜態檔，資料由 API 驗證登入";
            endpoints["/mobile/mfg"] = mobile;
            endpoints["/mobile/inv"] = mobile;
            endpoints["/api/mobile/push/vapid-key"] = "推播訂閱用的公鑰，本來就是給瀏覽器的";
            endpoints["/api/telemetry/events"] = "登入頁出錯也要收得到；未登入只收錯誤，有筆數上限與限流";
        }
    }
}
