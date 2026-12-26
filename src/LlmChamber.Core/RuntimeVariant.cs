namespace LlmChamber;

/// <summary>
/// Ollamaランタイムバイナリのバリアント。
/// 同梱するGPUライブラリの違いを表す。
/// </summary>
public enum RuntimeVariant
{
    /// <summary>
    /// 自動選択。Windows は CpuOnly と同じ軽量構成、Linux は GPU を検出して選択する。
    /// </summary>
    Auto = 0,

    /// <summary>CUDA対応フルバイナリ（Nvidia GPUの性能を優先する場合。Win x64 の取得は約1.8GB）</summary>
    Full,

    /// <summary>AMD ROCm対応バイナリ（ROCm対応のAMD GPU向け。Win x64 の取得は約380MB）</summary>
    Rocm,

    /// <summary>
    /// CUDA / ROCm を含まない軽量構成（Win x64 の取得は約38MB）。GPUの無効化ではなく、
    /// Windows では対応する専用GPUを Vulkan で利用する。Linux の配布物は Full と同じ。
    /// </summary>
    CpuOnly,
}
