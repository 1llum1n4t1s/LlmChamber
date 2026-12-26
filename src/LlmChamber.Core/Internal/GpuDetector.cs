using System.Diagnostics;

namespace LlmChamber.Internal;

/// <summary>GPUの検出情報。</summary>
internal sealed record GpuInfo(string Vendor, string Name);

/// <summary>
/// GPUの自動検出。
/// 検出結果に基づいて推奨RuntimeVariantを返す。
/// </summary>
internal static class GpuDetector
{
    /// <summary>推奨RuntimeVariantを検出する。</summary>
    public static RuntimeVariant DetectRecommendedVariant()
        => DetectRecommendedVariant(PlatformInfo.GetCurrentOs(), RunCommand);

    internal static RuntimeVariant DetectRecommendedVariant(
        OsPlatform os,
        Func<string, string, string> commandRunner)
    {
        // Windows の軽量構成は Vulkan で各社の GPU を利用できるため、GPU の種類で大容量のライブラリを選び分けない。
        if (os == OsPlatform.Windows)
        {
            return RuntimeVariant.CpuOnly;
        }

        var gpu = DetectGpu(os, commandRunner);
        if (gpu is null)
        {
            return RuntimeVariant.CpuOnly;
        }

        return gpu.Vendor.ToUpperInvariant() switch
        {
            "NVIDIA" or "NVIDIA CORPORATION" => RuntimeVariant.Full,
            "AMD" or "ADVANCED MICRO DEVICES" or "ADVANCED MICRO DEVICES, INC." => RuntimeVariant.Rocm,
            // Intel GPUはCUDA/ROCmに対応しないため、Ollamaではフル版(CUDA)でもCPUフォールバック可能
            "INTEL" or "INTEL CORPORATION" => RuntimeVariant.Full,
            _ => RuntimeVariant.CpuOnly,
        };
    }

    /// <summary>GPUハードウェア情報を検出する（Windows は検出しない）。</summary>
    internal static GpuInfo? DetectGpu(
        OsPlatform os,
        Func<string, string, string> commandRunner)
    {
        return os switch
        {
            OsPlatform.Linux => DetectGpuLinux(commandRunner),
            OsPlatform.MacOS => DetectGpuMacOs(commandRunner),
            _ => null,
        };
    }

    private static GpuInfo? DetectGpuLinux(Func<string, string, string> commandRunner)
    {
        string output = commandRunner("lspci", "-nn");
        GpuInfo? firstGpu = null;
        foreach (string line in output.Split('\n'))
        {
            if (!line.Contains("VGA", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("3D controller", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("Display controller", StringComparison.OrdinalIgnoreCase))
                continue;

            string vendor = line.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "NVIDIA" :
                            line.Contains("AMD", StringComparison.OrdinalIgnoreCase) ? "AMD" :
                            line.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "Intel" : "Unknown";

            var gpuInfo = new GpuInfo(vendor, line.Trim());

            // 専用GPUを優先（内蔵GPUやサーバー管理用のVGAが先に並ぶことがある）
            if (IsDiscreteGpu(vendor))
                return gpuInfo;

            firstGpu ??= gpuInfo;
        }

        return firstGpu;
    }

    private static GpuInfo? DetectGpuMacOs(Func<string, string, string> commandRunner)
    {
        // macOSはApple Silicon (Metal) を使用。バリアント選択は不要（単一バイナリ）。
        string output = commandRunner("sysctl", "-n machdep.cpu.brand_string");
        bool isAppleSilicon = output.Contains("Apple", StringComparison.OrdinalIgnoreCase);
        return new GpuInfo(
            isAppleSilicon ? "Apple" : "Intel",
            output.Trim());
    }

    private static bool IsDiscreteGpu(string vendor)
    {
        string v = vendor.ToUpperInvariant();
        return v.Contains("NVIDIA") || v.Contains("AMD") || v.Contains("ADVANCED MICRO");
    }

    private static string RunCommand(string fileName, string arguments)
    {
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (!process.Start())
        {
            throw new InvalidOperationException($"'{fileName}' によるハードウェア検出を開始できませんでした。");
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(5000))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* ベストエフォート */ }
            throw new TimeoutException($"'{fileName}' によるハードウェア検出がタイムアウトしました。");
        }

        string output = outputTask.GetAwaiter().GetResult();
        string error = errorTask.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"'{fileName}' によるハードウェア検出に失敗しました (exit code: {process.ExitCode})。{Environment.NewLine}{error}".TrimEnd());
        }

        return output;
    }
}
