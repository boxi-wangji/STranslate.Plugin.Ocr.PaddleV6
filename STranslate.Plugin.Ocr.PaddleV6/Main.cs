using Microsoft.Extensions.Logging;
using OpenCvSharp;
using SharpCompress.Archives;
using SharpCompress.Archives.GZip;
using SharpCompress.Archives.Tar;
using Sdcb.OpenVINO.PaddleOCR;
using Sdcb.OpenVINO.PaddleOCR.Models;
using Sdcb.OpenVINO.PaddleOCR.Models.Details;
using Sdcb.OpenVINO.PaddleOCR.Models.Online;
using STranslate.Plugin.Ocr.PaddleV6.View;
using STranslate.Plugin.Ocr.PaddleV6.ViewModel;
using System.IO;
using Control = System.Windows.Controls.Control;

namespace STranslate.Plugin.Ocr.PaddleV6;

/// <summary>
///     <see href="https://www.paddleocr.ai/main/version3.x/algorithm/PP-OCRv6/PP-OCRv6_multi_languages.html"/>
/// </summary>
public class Main : IOcrPlugin
{
    private readonly SemaphoreSlim _modelLock = new(1, 1);
    private Control? _settingUi;
    private SettingsViewModel? _viewModel;
    private Settings Settings { get; set; } = null!;
    private IPluginContext Context { get; set; } = null!;

    public IEnumerable<LangEnum> SupportedLanguages =>
    [
        LangEnum.Auto,
        LangEnum.ChineseSimplified,
        LangEnum.ChineseTraditional,
        LangEnum.English,
        LangEnum.Korean,
        LangEnum.Japanese,
    ];

    public Control GetSettingUI()
    {
        _viewModel ??= new SettingsViewModel(Context, Settings);
        _settingUi ??= new SettingsView { DataContext = _viewModel };
        return _settingUi;
    }

    public void Init(IPluginContext context)
    {
        Context = context;
        Settings.DefaultPath = context.MetaData.PluginCacheDirectoryPath;
        Settings = context.LoadSettingStorage<Settings>();
        if (string.IsNullOrWhiteSpace(Settings.ModelsDirectory)
            || !Path.IsPathRooted(Settings.ModelsDirectory))
        {
            Settings.ModelsDirectory = Path.Combine(Settings.DefaultPath, "Models");
            context.SaveSettingStorage<Settings>();
        }
    }

    public void Dispose()
    {
        _settingUi = null;
        _viewModel = null;
        _modelLock.Dispose();
    }

    public bool SupportBoxPoints() => true;

    public async Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken)
    {
        var result = new OcrResult();

        try
        {
            // 创建超时取消令牌（默认30秒超时）
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            // 在线程池中异步执行同步的OCR操作，避免阻塞当前线程
            var ocrResult = await Task.Run(() =>
            {
                combinedCts.Token.ThrowIfCancellationRequested();
                var model = GetModelAsync(combinedCts.Token).GetAwaiter().GetResult();
                using PaddleOcrAll engine = new(model);
                using Mat src = Cv2.ImDecode(request.ImageData, ImreadModes.Color);
                return engine.Run(src);
            }, combinedCts.Token);

            if (ocrResult?.Regions != null && ocrResult.Regions.Length > 0)
            {
                foreach (var block in ocrResult.Regions)
                {
                    var ocrContent = new OcrContent() { Text = block.Text };
                    // 实现坐标转换：从 RotatedRect 获取 4 个顶点坐标
                    var points = block.Rect.Points();
                    foreach (var point in points)
                    {
                        ocrContent.BoxPoints.Add(new BoxPoint(point.X, point.Y));
                    }
                    result.OcrContents.Add(ocrContent);
                }
                return result;
            }
            return result.Fail("识别结果为空");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            Context.Logger.LogWarning("PaddleOCR V6 recognition timed out after 30 seconds");
            return result.Fail("识别操作超时（30秒）");
        }
        catch (Exception ex)
        {
            Context.Logger.LogError(ex, "PaddleOCR V6 recognition failed");
            return result.Fail($"识别过程中发生错误: {ex.Message}");
        }
    }

    private async Task<FullOcrModel> GetModelAsync(CancellationToken cancellationToken)
    {
        await _modelLock.WaitAsync(cancellationToken);
        try
        {
            var onlineModel = Settings.ModelSize switch
            {
                "Tiny" => OnlineFullModels.ChineseV6Tiny,
                "Medium" => OnlineFullModels.ChineseV6Medium,
                _ => OnlineFullModels.ChineseV6Small,
            };

            var detDirectory = await EnsureModelAsync(
                onlineModel.DetModel.Name,
                onlineModel.DetModel.Uri,
                ["inference.onnx"],
                cancellationToken);
            var clsDirectory = await EnsureModelAsync(
                onlineModel.ClsModel!.Name,
                onlineModel.ClsModel.Uri,
                ["inference.onnx", "inference.yml"],
                cancellationToken);
            var recDirectory = await EnsureModelAsync(
                onlineModel.RecModel.Name,
                onlineModel.RecModel.Uri,
                ["inference.onnx", "inference.yml"],
                cancellationToken);
            var docDirectory = await EnsureModelAsync(
                onlineModel.DocOrientationModel!.Name,
                onlineModel.DocOrientationModel.Uri,
                ["inference.onnx", "inference.yml"],
                cancellationToken);

            return new FullOcrModel(
                new FileOnnxDetectionModel(detDirectory, ModelVersion.V6),
                new FileOnnxClassificationModel(clsDirectory, ModelVersion.V6),
                new FileOnnxRecognizationModel(recDirectory, ModelVersion.V6),
                new FileDocumentOrientationClassificationModel(docDirectory));
        }
        finally
        {
            _modelLock.Release();
        }
    }

    private async Task<string> EnsureModelAsync(
        string name,
        Uri uri,
        string[] expectedFiles,
        CancellationToken cancellationToken)
    {
        var modelDirectory = Path.Combine(Settings.ModelsDirectory, name);
        Directory.CreateDirectory(modelDirectory);
        if (HasCompleteModel(modelDirectory, expectedFiles))
        {
            return modelDirectory;
        }

        var archiveName = Path.GetFileName(uri.LocalPath);
        var archivePath = Path.Combine(modelDirectory, archiveName);
        if (!File.Exists(archivePath) || new FileInfo(archivePath).Length == 0)
        {
            await Context.HttpService.DownloadFileAsync(
                uri.ToString(),
                modelDirectory,
                archiveName,
                cancellationToken: cancellationToken);
        }

        await Task.Run(() => ExtractArchive(archivePath, modelDirectory, cancellationToken), cancellationToken);
        if (!HasCompleteModel(modelDirectory, expectedFiles))
        {
            throw new InvalidDataException($"模型 {name} 下载或解压不完整");
        }

        File.Delete(archivePath);
        return modelDirectory;
    }

    private static bool HasCompleteModel(string directory, IEnumerable<string> expectedFiles) =>
        expectedFiles.All(fileName =>
        {
            var path = Path.Combine(directory, fileName);
            return File.Exists(path) && new FileInfo(path).Length > 0;
        });

    private static void ExtractArchive(string archivePath, string destinationDirectory, CancellationToken cancellationToken)
    {
        using var archive = ArchiveFactory.Open(archivePath);
        if (archive is GZipArchive)
        {
            using var stream = archive.Entries.Single().OpenEntryStream();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            buffer.Position = 0;
            using var innerArchive = ArchiveFactory.Open(buffer);
            ExtractEntries(innerArchive, destinationDirectory, cancellationToken);
            return;
        }

        ExtractEntries(archive, destinationDirectory, cancellationToken);
    }

    private static void ExtractEntries(IArchive archive, string destinationDirectory, CancellationToken cancellationToken)
    {
        var entries = archive.Entries
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
            .Cast<IArchiveEntry>()
            .ToList();
        var commonDirectory = GetCommonTopLevelDirectory(entries);
        var destinationRoot = Path.GetFullPath(destinationDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = entry.Key!.Replace('\\', '/').Trim('/');
            if (commonDirectory != null)
            {
                var prefix = commonDirectory + "/";
                relativePath = relativePath.StartsWith(prefix, StringComparison.Ordinal)
                    ? relativePath[prefix.Length..]
                    : relativePath == commonDirectory ? string.Empty : relativePath;
            }

            if (string.IsNullOrEmpty(relativePath))
            {
                continue;
            }

            var destinationPath = Path.GetFullPath(Path.Combine(
                destinationDirectory,
                relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!destinationPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"模型压缩包包含非法路径: {relativePath}");
            }

            if (entry.IsDirectory)
            {
                Directory.CreateDirectory(destinationPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            using var input = entry.OpenEntryStream();
            using var output = File.Create(destinationPath);
            input.CopyTo(output);
        }
    }

    private static string? GetCommonTopLevelDirectory(IEnumerable<IArchiveEntry> entries)
    {
        string? commonDirectory = null;
        foreach (var entry in entries.Where(entry => !entry.IsDirectory))
        {
            var segments = entry.Key!.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length <= 1)
            {
                return null;
            }

            if (commonDirectory == null)
            {
                commonDirectory = segments[0];
            }
            else if (!string.Equals(commonDirectory, segments[0], StringComparison.Ordinal))
            {
                return null;
            }
        }

        return commonDirectory;
    }
}
