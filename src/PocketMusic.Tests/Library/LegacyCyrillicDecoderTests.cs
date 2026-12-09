using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Tests.Library;

/// <summary>
/// The cp1251 rule on single strings.
/// </summary>
public sealed class LegacyCyrillicDecoderTests
{
    [TestCase("Êèíî", "Кино")]
    [TestCase("Ãðóïïà êðîâè", "Группа крови")]
    [TestCase("Àêâàðèóì", "Аквариум")]
    public void Mojibake_IsRecognisedAndDecoded(string field, string expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(LegacyCyrillicDecoder.LooksLikeMojibake(field), Is.True);
            Assert.That(LegacyCyrillicDecoder.TryDecode(field), Is.EqualTo(expected));
        });
    }

    [TestCase("Café del Mar")]
    [TestCase("Motörhead")]
    [TestCase("Björk")]
    [TestCase("Plain ASCII")]
    [TestCase("Кино")]
    public void NotMojibake_IsLeftAlone(string field)
    {
        Assert.That(LegacyCyrillicDecoder.LooksLikeMojibake(field), Is.False);
    }

    [Test]
    public void ByteUndefinedInCp1251_IsNotDecoded()
    {
        // 0x98 has no character in cp1251.
        Assert.That(LegacyCyrillicDecoder.TryDecode("\u0098ÀÁ"), Is.Null);
    }

    [Test]
    public void OneMojibakeField_DecodesTheFilesOtherSingleByteFields()
    {
        var fields = new Dictionary<string, string>
        {
            ["artist"] = "Êèíî",
            ["album"] = "¨",
            ["genre"] = "Rock",
        };

        var decoded = LegacyCyrillicDecoder.DecodeFile(fields);

        Assert.Multiple(() =>
        {
            Assert.That(decoded["artist"], Is.EqualTo("Кино"));
            Assert.That(decoded["album"], Is.EqualTo("Ё"), "A short field without letters is decoded with the rest of the file.");
            Assert.That(decoded["genre"], Is.EqualTo("Rock"));
        });
    }

    [Test]
    public void NoMojibakeField_LeavesTheFileAlone()
    {
        var fields = new Dictionary<string, string> { ["artist"] = "Motörhead", ["album"] = "¨" };

        Assert.That(LegacyCyrillicDecoder.DecodeFile(fields), Is.SameAs(fields));
    }

    [Test]
    public void MixedFile_DecodesCp1251FieldsAndKeepsGenuineLatin1()
    {
        var fields = new Dictionary<string, string>
        {
            ["artist"] = "Êèíî",
            ["title"] = "Café del Mar",
            ["album"] = "Motörhead Tribute",
            ["comment"] = "Êèíî feat. Ace",
        };

        var decoded = LegacyCyrillicDecoder.DecodeFile(fields);

        Assert.Multiple(() =>
        {
            Assert.That(decoded["artist"], Is.EqualTo("Кино"));
            Assert.That(decoded["title"], Is.EqualTo("Café del Mar"));
            Assert.That(decoded["album"], Is.EqualTo("Motörhead Tribute"));
            Assert.That(decoded["comment"], Is.EqualTo("Кино feat. Ace"));
        });
    }
}
