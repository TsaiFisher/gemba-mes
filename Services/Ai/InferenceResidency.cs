namespace SmartFactory.MES.Services.Ai;

/// <summary>模型目前跑在哪裡（B6 D4）。</summary>
public enum ModelPlacement
{
    /// <summary>整顆模型都在顯示記憶體。</summary>
    Gpu,
    /// <summary>完全在主記憶體，由 CPU 推論。</summary>
    Cpu,
    /// <summary>一部分在顯示記憶體、一部分在主記憶體：比全 GPU 慢很多，常是記憶體不夠的徵兆。</summary>
    Mixed,
}

/// <summary>
/// 一顆已載入模型的駐留資訊（Ollama <c>/api/ps</c> 的 <c>size</c>／<c>size_vram</c>）。
/// 值型別：只在報表頁首唯讀顯示，沒有任何表單繫結它。
/// </summary>
public readonly record struct ModelResidency(string Model, long SizeBytes, long VramBytes)
{
    /// <summary>依顯示記憶體佔比判定。<c>size</c> 為 0（服務沒回報）時當 CPU，不猜成 GPU。</summary>
    public ModelPlacement Placement =>
        VramBytes <= 0 || SizeBytes <= 0 ? ModelPlacement.Cpu
        : VramBytes >= SizeBytes ? ModelPlacement.Gpu
        : ModelPlacement.Mixed;
}

/// <summary>
/// 推論服務目前載入了哪些模型、各在 GPU 還是 CPU（B6 D4）。
///
/// <para><b>刻意不併進健康檢查的介面（<c>IOllamaDiagnostics</c>）</b>：加一個成員會讓每一個既有的測試替身
/// 當場編不過，而它們量的是與駐留位置無關的東西——延續 <c>ILlmToolClient</c>／<c>ILlmStreamClient</c>
/// 的既有模式，同一個實作。</para>
///
/// <para>走 GET、不經推論閘門：與健康檢查同一個理由，必須在系統忙碌時照樣答得出來。
/// 沒有載入任何模型（常駐時間到期）回空清單，不是錯誤。</para>
/// </summary>
public interface IInferenceResidency
{
    /// <summary>連不上或回應格式不對時擲出例外，由呼叫端決定怎麼呈現。</summary>
    Task<IReadOnlyList<ModelResidency>> GetResidencyAsync(CancellationToken ct = default);
}
