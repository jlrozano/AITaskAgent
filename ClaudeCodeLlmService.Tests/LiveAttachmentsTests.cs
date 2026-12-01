using System.IO.Compression;
using System.Text;
using AITaskAgent.LLM.Models;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// Skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c> (see <see cref="LiveFactAttribute"/>): attachments through the real <c>claude</c>, one call each with the
/// cheapest model and a budget of 0.03 USD. The role has no built-in tools, so the call only works if the provider adds Read and the attachments folder.
/// </summary>
public sealed class LiveAttachmentsTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<(LlmResult Result, string Report)> AskAsync(MessageAttachment attachment, string question)
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var request = _h.Request(
            "", new { Tools = "", Isolation = "Safe", RetryMaxAttempts = 1, MaxTurns = 4, MaxBudgetUsd = 0.03m, RequestTimeoutSeconds = 150 },
            conversation: c => c.AddUserMessage(question, [attachment]),
            system: "You are a careful assistant. Follow the instructions exactly.", baseUrl: path) with { Model = "haiku" };
        // The real CLI needs its own login: the whole environment of the host, for this test only.
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);

        var report = $"success={result.IsSuccess} error={result.Error?.Message}\ncontent={result.Content}\ncost={result.CostUsd} prompt={result.PromptTokens} model={result.Model}\n--- log\n{_h.Logger.All}";
        if (Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_OUT") is { Length: > 0 } output)
            File.AppendAllText(output, report + "\n=====\n");
        return (result, report);
    }

    [LiveFact]
    public async Task A_text_attachment_is_read_by_the_real_claude_through_its_Read_tool()
    {
        var word = "zorrillo" + Guid.NewGuid().ToString("N")[..6];
        var attachment = MessageAttachment.FromBytes(AttachmentKind.Pdf, "text/plain", Encoding.UTF8.GetBytes($"Internal note.\nThe secret word is {word}.\n"), "nota.txt");

        var (result, report) = await AskAsync(attachment, "What is the secret word in the attached file? Answer with the word only.");

        Assert.True(result.IsSuccess, report);
        Assert.Contains(word, result.Content);
    }

    [LiveFact]
    public async Task A_png_attachment_is_seen_by_the_real_claude_through_its_Read_tool()
    {
        var attachment = MessageAttachment.FromBytes(AttachmentKind.Image, "image/png", SolidPng(64, 64, 220, 20, 20), "cuadro.png");

        var (result, report) = await AskAsync(attachment, "The attached image is one solid color. What color is it? Answer with one English word.");

        Assert.True(result.IsSuccess, report);
        Assert.Contains("red", result.Content, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A valid RGB PNG of one color, written by hand (signature, IHDR, one IDAT, IEND).</summary>
    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using var raw = new MemoryStream();
        using (var zlib = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                zlib.WriteByte(0); // filter: none
                for (var x = 0; x < width; x++)
                {
                    zlib.WriteByte(r);
                    zlib.WriteByte(g);
                    zlib.WriteByte(b);
                }
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header, width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // bit depth
        header[9] = 2; // color type: RGB
        Chunk(png, "IHDR", header);
        Chunk(png, "IDAT", raw.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void Chunk(Stream to, string type, byte[] data)
    {
        var length = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        to.Write(length);
        var body = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
        to.Write(body);
        var crc = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(body));
        to.Write(crc);
    }

    private static uint Crc32(byte[] bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }
}
