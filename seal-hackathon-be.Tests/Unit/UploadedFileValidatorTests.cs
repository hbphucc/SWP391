using System.Text;
using SEAL.NET.Services.Common;

namespace SEAL.NET.Tests.Unit;

public class UploadedFileValidatorTests
{
    private static readonly byte[] Exe = [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00];
    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00];

    [Fact]
    public void Accepts_files_whose_content_matches_the_extension()
    {
        Assert.Null(UploadedFileValidator.Validate("report.pdf", "%PDF-1.7"u8));
        Assert.Null(UploadedFileValidator.Validate("REPORT.PDF", "%PDF-1.7"u8));
        Assert.Null(UploadedFileValidator.Validate("slides.pptx", Zip));
        Assert.Null(UploadedFileValidator.Validate("notes.md", "# Notes"u8));
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("photo.png")]
    [InlineData("slides.pptx")]
    [InlineData("image.webp")]
    [InlineData("source.tar")]
    public void Rejects_an_executable_renamed_to_an_allowed_extension(string fileName)
    {
        Assert.Contains("do not match", UploadedFileValidator.Validate(fileName, Exe));
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("page.html")]
    [InlineData("report.pdf.exe")]
    public void Rejects_extensions_that_are_not_on_the_list(string fileName)
    {
        Assert.Contains("not accepted", UploadedFileValidator.Validate(fileName, "%PDF"u8));
    }

    [Fact]
    public void Rejects_a_file_without_an_extension()
    {
        Assert.Equal("File must have an extension.", UploadedFileValidator.Validate("README", "text"u8));
    }

    [Fact]
    public void Rejects_a_file_shorter_than_its_signature()
    {
        Assert.NotNull(UploadedFileValidator.Validate("report.pdf", "%P"u8));
        Assert.NotNull(UploadedFileValidator.Validate("empty.pdf", []));
    }

    [Fact]
    public void Checks_markers_that_are_not_at_the_start_of_the_file()
    {
        Assert.Null(UploadedFileValidator.Validate("a.webp", "RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.NotNull(UploadedFileValidator.Validate("a.webp", "RIFF\0\0\0\0WAVEfmt "u8));

        var tar = new byte[UploadedFileValidator.SignatureProbeBytes];
        Encoding.ASCII.GetBytes("ustar").CopyTo(tar, 257);
        Assert.Null(UploadedFileValidator.Validate("a.tar", tar));
    }
}
