using EchoWave.Application.Abstractions;
using Microsoft.AspNetCore.Identity;
using StbImageSharp;
using StbImageWriteSharp;

namespace EchoWave.Infrastructure.Imaging;

/// <summary>PNG and JPEG decoding to 8-bit grayscale, and PNG encoding (stb_image ports, public domain / MIT).</summary>
public sealed class StbImageCodec : IImageCodec
{
    public GrayImage? TryDecodeGray(byte[] data)
    {
        try
        {
            var image = ImageResult.FromMemory(data, StbImageSharp.ColorComponents.Grey);
            return new GrayImage(image.Width, image.Height, image.Data);
        }
        catch (Exception)
        {
            return null; // not an image stb_image can read
        }
    }

    public byte[] EncodePng(GrayImage image)
    {
        using var stream = new MemoryStream();
        new ImageWriter().WritePng(image.Pixels, image.Width, image.Height, StbImageWriteSharp.ColorComponents.Grey, stream);
        return stream.ToArray();
    }
}

/// <summary>Password hashing with ASP.NET Core Identity's PBKDF2 hasher; only hashes are stored (NFR-SE-03).</summary>
public sealed class PasswordService : IPasswordService
{
    private static readonly object Subject = new();
    private readonly PasswordHasher<object> hasher = new();

    public string Hash(string password) => hasher.HashPassword(Subject, password);

    public bool Verify(string passwordHash, string password) =>
        hasher.VerifyHashedPassword(Subject, passwordHash, password) != PasswordVerificationResult.Failed;
}
