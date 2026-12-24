namespace PKHeX.Mobile.Services;

/// <summary>
/// 上下屏的**内容设计基准宽**（dp）。1.4.x 起模拟双屏已移除，本类只保留这两个排版基准：
///
/// 基准 = ANBERNIC RG DDS（上下屏同为 300ppi，分辨率比＝物理尺寸比）：
///   上屏 1200×720 @300 = 640×384dp  →  <see cref="DesignTopW"/>
///   下屏  960×720 @300 = 512×384dp  →  <see cref="DesignBottomW"/>
///
/// 上屏内容按 DesignTopW 排版；下屏 <c>BottomScreenPage</c> 按 DesignBottomW 排版后整体等比缩放到
/// 副屏实际宽度（512dp 设计宽 → 实际宽 ÷ 512）。
/// </summary>
public static class DualScreenLayout
{
    public const double DesignTopW    = 640;
    public const double DesignBottomW = 512;
}
