using System.Text.Json;
using LlmChamber.Internal;
using LlmChamber.Internal.Api;
using Xunit;

namespace LlmChamber.Tests;

/// <summary>Vision (multimodal) 対応の単体テスト。</summary>
public class VisionTests
{
    [Fact]
    public void OllamaApiClient_FilterImages_NullReturnsNull()
    {
        Assert.Null(OllamaApiClient.FilterImages(null));
    }

    [Fact]
    public void OllamaApiClient_FilterImages_EmptyListReturnsNull()
    {
        Assert.Null(OllamaApiClient.FilterImages(Array.Empty<byte[]>()));
    }

    [Fact]
    public void OllamaApiClient_FilterImages_AllEmptyOrNullReturnsNull()
    {
        Assert.Null(OllamaApiClient.FilterImages(new byte[]?[] { Array.Empty<byte>(), null }!));
    }

    [Fact]
    public void OllamaApiClient_FilterImages_NothingToRemove_ReturnsSameList()
    {
        byte[] image = [0x01, 0x02, 0x03, 0xFF];
        IReadOnlyList<byte[]> input = new[] { image };

        Assert.Same(input, OllamaApiClient.FilterImages(input));
    }

    [Fact]
    public void OllamaApiClient_FilterImages_SkipsEmptyAndNull()
    {
        byte[] image1 = [0x01, 0x02];
        byte[] image2 = [0x03];
        var result = OllamaApiClient.FilterImages(new byte[]?[] { image1, Array.Empty<byte>(), null, image2 }!);

        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
        Assert.Same(image1, result[0]);
        Assert.Same(image2, result[1]);
    }

    [Fact]
    public void GenerateRequest_WithImages_SerializesImagesField()
    {
        byte[] image = [0x89, 0x50];
        var request = new GenerateRequest
        {
            Model = "gemma3:4b",
            Prompt = "describe this image",
            Images = new List<byte[]> { image },
        };

        string json = JsonSerializer.Serialize(request, OllamaJsonContext.Instance.GenerateRequest);
        using var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.TryGetProperty("images", out var imagesEl));
        Assert.Equal(JsonValueKind.Array, imagesEl.ValueKind);
        Assert.Equal(1, imagesEl.GetArrayLength());
        Assert.Equal(image, imagesEl[0].GetBytesFromBase64());
    }

    [Fact]
    public void GenerateRequest_WithoutImages_OmitsImagesField()
    {
        var request = new GenerateRequest
        {
            Model = "phi4-mini",
            Prompt = "hello",
        };

        string json = JsonSerializer.Serialize(request, OllamaJsonContext.Instance.GenerateRequest);
        using var doc = JsonDocument.Parse(json);

        // imagesプロパティはWhenWritingNullでスキップされる
        Assert.False(doc.RootElement.TryGetProperty("images", out _));
    }

    [Fact]
    public void ChatRequest_WithImages_SerializesBase64ImagesPerMessage()
    {
        byte[] image1 = [0x01, 0x02, 0x03, 0xFF, 0xFE];
        byte[] image2 = [0xFB, 0xEF, 0xBE];
        var request = new ChatRequest
        {
            Model = "gemma3:4b",
            Messages =
            [
                new OllamaRequestMessage { Role = "user", Content = "describe", Images = new[] { image1, image2 } },
                new OllamaRequestMessage { Role = "assistant", Content = "ok" },
            ],
        };

        string json = JsonSerializer.Serialize(request, OllamaJsonContext.Instance.ChatRequest);
        using var doc = JsonDocument.Parse(json);
        var messages = doc.RootElement.GetProperty("messages");

        Assert.True(messages[0].TryGetProperty("images", out var imagesEl));
        Assert.Equal(2, imagesEl.GetArrayLength());
        Assert.Equal(image1, imagesEl[0].GetBytesFromBase64());
        Assert.Equal(image2, imagesEl[1].GetBytesFromBase64());
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("describe", messages[0].GetProperty("content").GetString());
        Assert.False(messages[1].TryGetProperty("images", out _));
    }

    [Fact]
    public void VisionPresets_AllHaveValidConfiguration()
    {
        var visionPresets = new[] { "gemma3-4b", "qwen2.5vl-3b", "llava-7b" };
        foreach (string id in visionPresets)
        {
            var preset = OllamaModels.FindPreset(id);
            Assert.NotNull(preset);
            Assert.Contains("Vision", preset.DisplayName);
            Assert.True(preset.ApproximateDownloadSize > 0);
            Assert.True(preset.RecommendedMinRam > 0);
        }
    }
}
