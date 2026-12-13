using System.Text;

using RetroDownfall.Arcanum.Api.Intelligence;

namespace RetroDownfall.Arcanum.Tests.Intelligence;

public sealed class OllamaGgufTokenizerTests
{
    [Fact]
    public void Reads_bounded_string_array_in_asset_order()
    {
        using BinaryReader reader = Array("tokenizer.ggml.tokens", 9, 8, 2, "a", "é");

        Assert.Equal(["a", "é"], OllamaQwenTokenizer.ReadGgufStringArray(reader, "tokenizer.ggml.tokens", 2));
    }

    [Theory]
    [InlineData("tokenizer.ggml.merges", 9U, 8U, 1UL, 1)]
    [InlineData("tokenizer.ggml.tokens", 7U, 8U, 1UL, 1)]
    [InlineData("tokenizer.ggml.tokens", 9U, 9U, 1UL, 1)]
    [InlineData("tokenizer.ggml.tokens", 9U, 8U, 248_321UL, 248_321)]
    [InlineData("tokenizer.ggml.tokens", 9U, 8U, ulong.MaxValue, 1)]
    public void Refuses_unexpected_metadata_before_allocating_entries(
        string key, uint arrayType, uint elementType, ulong count, int expectedCount)
    {
        using BinaryReader reader = Array(key, arrayType, elementType, count, "a");

        Assert.Throws<InvalidDataException>(() =>
            OllamaQwenTokenizer.ReadGgufStringArray(reader, "tokenizer.ggml.tokens", expectedCount));
    }

    [Fact]
    public void Refuses_oversized_string_and_truncated_array()
    {
        using BinaryReader oversized = Array("tokenizer.ggml.tokens", 9, 8, 1, new string('x', 258));

        Assert.Throws<InvalidDataException>(() =>
            OllamaQwenTokenizer.ReadGgufStringArray(oversized, "tokenizer.ggml.tokens", 1));

        using BinaryReader truncated = Array("tokenizer.ggml.tokens", 9, 8, 2, "a");

        Assert.Throws<EndOfStreamException>(() =>
            OllamaQwenTokenizer.ReadGgufStringArray(truncated, "tokenizer.ggml.tokens", 2));
    }

    private static BinaryReader Array(string key, uint arrayType, uint elementType, ulong count, params string[] entries)
    {
        MemoryStream stream = new();

        using (BinaryWriter writer = new(stream, Encoding.UTF8, leaveOpen: true))
        {
            WriteString(writer, key);

            writer.Write(arrayType);

            writer.Write(elementType);

            writer.Write(count);

            foreach (string entry in entries)
            {
                WriteString(writer, entry);
            }
        }

        stream.Position = 0;

        return new BinaryReader(stream, Encoding.UTF8);
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);

        writer.Write((ulong)bytes.Length);

        writer.Write(bytes);
    }
}
