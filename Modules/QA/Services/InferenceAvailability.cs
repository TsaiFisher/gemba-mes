using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace SmartFactory.MES.Modules.QA.Services;

/// <summary>最近一次推論服務故障的快照。<c>readonly record struct</c>：見 <c>ParsedChunk</c> 對 R5b 的說明。</summary>
public readonly record struct InferenceOutage(DateTimeOffset Since, DateTimeOffset RetryAt, string Reason);

/// <summary>
/// 推論服務的斷路器：記住「剛剛連不上／沒有回應」，冷卻期內的請求**直接失敗、不再去等**。
///
/// <para><b>要解的問題</b>（2026-11-20 實測）：Ollama 活著卻不回應（記憶體不足、模型載入中、CPU 滿載）時，
/// 每一次呼叫都要等滿 <see cref="OllamaClient.TimeoutSecondsKey"/>（預設 180 秒）才會失敗。
/// 一題要走「查詢嵌入＋生成」兩次，還可能排在啟動時的背景補嵌入後面——實測單題 544 秒才報錯，
/// 而使用者從頭到尾只看到轉圈。服務連不上（拒絕連線）時失敗很快，不是這裡要處理的形狀。</para>
///
/// <para><b>只記傳輸層故障</b>（連不上、逾時）。HTTP 4xx／5xx（模型沒拉、參數錯）代表服務**有回應**，
/// 那是組態問題，擋住後續請求不會讓它變好，反而會讓「修好組態」之後還要再等一個冷卻期。</para>
///
/// <para><b>怎麼恢復</b>：冷卻期過後的第一個請求就是試探——成功就解除，失敗就重新計時。
/// 健康檢查（開啟 Q&amp;A 頁面）收到任何回應也會解除，所以服務修好後重新整理頁面即可，不必等冷卻期。</para>
///
/// <para><b>Singleton。</b>狀態就是全站共用的那一個事實（推論服務只有一個），不分使用者。</para>
/// </summary>
public interface IInferenceAvailability
{
    /// <summary>冷卻期內回 <c>true</c> 並給出故障快照。</summary>
    bool TryGetOutage(out InferenceOutage outage);

    /// <summary>連不上或逾時。<paramref name="reason"/> 給維運看（寫進日誌與例外訊息），不給一般使用者。</summary>
    void ReportTransportFailure(string reason);

    /// <summary>收到推論服務的任何回應（含錯誤狀態碼）。</summary>
    void ReportReachable();
}

public class InferenceAvailability : IInferenceAvailability
{
    public const string CooldownSecondsKey = "Features:QaAssistant:UnavailableCooldownSeconds";

    /// <summary>
    /// 冷卻期。太短等於沒有（下一題又去等 180 秒）；太長則服務恢復後要白等。
    /// 60 秒是「一個人看完錯誤訊息、決定要不要再問一次」的時間量級；
    /// 服務修好的人重新整理 Q&amp;A 頁面就會立刻解除（健康檢查），不受這個值限制。
    /// </summary>
    public const int DefaultCooldownSeconds = 60;

    private readonly TimeSpan _cooldown;
    private readonly TimeProvider _clock;
    private readonly ILogger<InferenceAvailability>? _log;
    private readonly object _sync = new();
    private InferenceOutage? _outage;

    public InferenceAvailability(IConfiguration configuration, ILogger<InferenceAvailability>? log = null,
                                 TimeProvider? clock = null)
    {
        var seconds = configuration.GetValue<int?>(CooldownSecondsKey);
        _cooldown = TimeSpan.FromSeconds(seconds is > 0 ? seconds.Value : DefaultCooldownSeconds);
        _clock = clock ?? TimeProvider.System;
        _log = log;
    }

    public TimeSpan Cooldown => _cooldown;

    public bool TryGetOutage(out InferenceOutage outage)
    {
        lock (_sync)
        {
            if (_outage is { } o && _clock.GetUtcNow() < o.RetryAt)
            {
                outage = o;
                return true;
            }
        }
        outage = default;
        return false;
    }

    public void ReportTransportFailure(string reason)
    {
        var now = _clock.GetUtcNow();
        bool first;
        lock (_sync)
        {
            first = _outage is null;
            _outage = new InferenceOutage(_outage?.Since ?? now, now + _cooldown, reason);
        }
        if (first)
            _log?.LogWarning("推論服務沒有回應，{Seconds} 秒內的提問將直接回覆無法使用：{Reason}",
                (int)_cooldown.TotalSeconds, reason);
    }

    public void ReportReachable()
    {
        InferenceOutage? was;
        lock (_sync)
        {
            was = _outage;
            _outage = null;
        }
        if (was is { } o)
            _log?.LogInformation("推論服務已恢復回應（中斷約 {Seconds} 秒）。",
                (int)(_clock.GetUtcNow() - o.Since).TotalSeconds);
    }
}

/// <summary>不追蹤：給直接 new <see cref="OllamaClient"/> 的既有測試用，行為等同沒有斷路器。</summary>
public sealed class NullInferenceAvailability : IInferenceAvailability
{
    public static readonly NullInferenceAvailability Instance = new();
    private NullInferenceAvailability() { }
    public bool TryGetOutage(out InferenceOutage outage) { outage = default; return false; }
    public void ReportTransportFailure(string reason) { }
    public void ReportReachable() { }
}

/// <summary>斷路器開著，這次沒有送出。對使用者顯示專用訊息（引導改用手冊搜尋），不是通用的「暫時無法回答」。</summary>
public class InferenceUnavailableException : OllamaException
{
    public InferenceUnavailableException(string message) : base(message) { }
}
