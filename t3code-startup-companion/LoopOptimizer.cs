using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

internal static class LoopOptimizer
{
    internal static async Task RunAsync(string source, string output, CancellationToken shutdown)
    {
        var info = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(TranscodeScript)) })
            info.ArgumentList.Add(arg);
        // Fixed script only. File paths are data, never interpolated into script text.
        info.Environment["T3_LOOP_INPUT"] = source;
        info.Environment["T3_LOOP_OUTPUT"] = output;
        using var worker = Process.Start(info) ?? throw new IOException("未能启动 Windows 视频编码器。");
        var stdout = worker.StandardOutput.ReadToEndAsync();
        var stderr = worker.StandardError.ReadToEndAsync();
        try { worker.PriorityClass = ProcessPriorityClass.BelowNormal; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try { await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { if (!worker.HasExited) worker.Kill(true); } catch (InvalidOperationException) { }
            await worker.WaitForExitAsync().ConfigureAwait(false);
            shutdown.ThrowIfCancellationRequested();
            throw new IOException("转码超时，原视频未改变。");
        }
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        if (worker.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length < 1024 ||
            !stdout.Result.Contains("T3_LOOP_OK", StringComparison.Ordinal))
            throw new IOException("Windows 编码器未生成可用副本。请检查视频格式及 Windows 媒体功能。");
    }

    private const string TranscodeScript = """
$ErrorActionPreference = 'Stop'
try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $fileType = [Windows.Storage.StorageFile,Windows.Storage,ContentType=WindowsRuntime]
    $metaType = [Windows.Storage.FileProperties.VideoProperties,Windows.Storage,ContentType=WindowsRuntime]
    $resultType = [Windows.Media.Transcoding.PrepareTranscodeResult,Windows.Media.Transcoding,ContentType=WindowsRuntime]
    $methods = [System.WindowsRuntimeSystemExtensions].GetMethods()
    $awaitOperation = $methods | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and
        $_.GetGenericArguments().Length -eq 1 -and $_.GetParameters().Length -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name.StartsWith('IAsyncOperation')
    } | Select-Object -First 1
    $awaitProgress = $methods | Where-Object {
        $_.Name -eq 'AsTask' -and $_.IsGenericMethodDefinition -and
        $_.GetGenericArguments().Length -eq 1 -and $_.GetParameters().Length -eq 1 -and
        $_.GetParameters()[0].ParameterType.Name.StartsWith('IAsyncActionWithProgress')
    } | Select-Object -First 1
    function Await-Operation($operation, [Type]$result) {
        $task = $awaitOperation.MakeGenericMethod($result).Invoke($null, @($operation))
        return ,$task.GetAwaiter().GetResult()
    }
    $inputFile = Await-Operation ($fileType::GetFileFromPathAsync($env:T3_LOOP_INPUT)) $fileType
    $outputFile = Await-Operation ($fileType::GetFileFromPathAsync($env:T3_LOOP_OUTPUT)) $fileType
    $meta = Await-Operation ($inputFile.Properties.GetVideoPropertiesAsync()) $metaType
    $width = [double]$meta.Width
    $height = [double]$meta.Height
    if ($width -le 0 -or $height -le 0) { throw 'Input video dimensions are unavailable.' }
    $fps = 24
    try {
        $properties = Await-Operation ($inputFile.Properties.RetrievePropertiesAsync([string[]]@('System.Video.FrameRate'))) ([System.Collections.Generic.IDictionary[string,object]])
        if ($properties.ContainsKey('System.Video.FrameRate') -and $properties['System.Video.FrameRate'] -gt 0) {
            $fps = [Math]::Max(1, [Math]::Min(24, [double]$properties['System.Video.FrameRate'] / 1000))
        }
    } catch { }
    $scale = [Math]::Min(1, [Math]::Min(1280 / [Math]::Max($width, $height), 720 / [Math]::Min($width, $height)))
    $profile = [Windows.Media.MediaProperties.MediaEncodingProfile,Windows.Media.MediaProperties,ContentType=WindowsRuntime]::CreateMp4(
        [Windows.Media.MediaProperties.VideoEncodingQuality,Windows.Media.MediaProperties,ContentType=WindowsRuntime]::HD720p)
    $profile.Video.Width = [uint32][Math]::Max(2, 2 * [Math]::Floor($width * $scale / 2))
    $profile.Video.Height = [uint32][Math]::Max(2, 2 * [Math]::Floor($height * $scale / 2))
    $profile.Video.FrameRate.Numerator = [uint32][Math]::Round($fps * 1000)
    $profile.Video.FrameRate.Denominator = 1000
    $profile.Video.Bitrate = [uint32][Math]::Max(200000, [Math]::Min(2000000, $profile.Video.Width * $profile.Video.Height * $fps * 0.09))
    $profile.Audio = $null
    $encoder = [Windows.Media.Transcoding.MediaTranscoder,Windows.Media.Transcoding,ContentType=WindowsRuntime]::new()
    $encoder.AlwaysReencode = $true
    $encoder.HardwareAccelerationEnabled = $true
    $prepared = Await-Operation ($encoder.PrepareFileTranscodeAsync($inputFile, $outputFile, $profile)) $resultType
    if (-not $prepared.CanTranscode) {
        $encoder.HardwareAccelerationEnabled = $false
        $prepared = Await-Operation ($encoder.PrepareFileTranscodeAsync($inputFile, $outputFile, $profile)) $resultType
    }
    if (-not $prepared.CanTranscode) { throw "Cannot transcode: $($prepared.FailureReason)" }
    $task = $awaitProgress.MakeGenericMethod([double]).Invoke($null, @($prepared.TranscodeAsync()))
    $task.GetAwaiter().GetResult()
    Write-Output 'T3_LOOP_OK'
} catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 1
}
""";
}
