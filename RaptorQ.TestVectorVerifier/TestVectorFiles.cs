using System.IO.Compression;
using System.Security.Cryptography;

/// <summary>
/// Obtains the official RFC 6330 test vectors and their input text. They are not stored in the
/// repository: missing files are downloaded from their publishers, and every file is checked
/// against a pinned SHA-256 before it is used.
/// </summary>
internal static class TestVectorFiles
{
    // Qualcomm contribution S4-120717 to 3GPP SA4 meeting 69 (May 2012). The vectors are in the
    // nested archive 6330_Test_Vectors.zip.
    private const string VectorArchiveUrl = "https://www.3gpp.org/ftp/tsg_sa/WG4_CODEC/TSGS4_69/Docs/S4-120717.zip";
    private const string NestedArchiveName = "6330_Test_Vectors.zip";

    // The object the vectors encode.
    private const string DickensUrl = "https://introcs.cs.princeton.edu/java/data/dickens.txt";

    internal const string DickensFileName = "dickens.txt";

    private static readonly (string Name, string Sha256)[] Vectors =
    {
        ("TestVector_1_K32_N128_T256.txt", "5c6930e50e117f8097669b9322f2d70d98d7dc5d80f7e07ac1c64623786d2a37"),
        ("TestVector_2_K128_N180_T64.txt", "85ceee66619a021078cb3d0caf6521d47cb4f5ef0e7bb3d2df6ef035fa91b851"),
        ("TestVector_3_K256_N1024_T32.txt", "174487defcdf4eb2b7fbceaba359e211eb546f32d3e78b21935b4ce243c21c9f"),
        ("TestVector_4_K1024_N3072_T256.txt", "5a422fa50ea2640eeb0d11a4260177ee9bcf69a662277f5d947121cf0fb47c4a"),
        ("TestVector_5_K8192_N30000_T32.txt", "b2136b13f6d22950e793fdf9aff787baae35f6730262541f1bf43efdbdb1ceef"),
    };

    private const string DickensSha256 = "f50c127059c81aa54151020f38b0cc0ff7b5318d66b26e98288540decf34aaa2";

    /// <summary>
    /// Makes sure the five vector files and dickens.txt are in <paramref name="directory"/> with the
    /// expected contents, downloading the ones that are missing.
    /// </summary>
    /// <returns>The full paths of the five vector files, in order.</returns>
    public static IReadOnlyList<string> EnsurePresent(string directory)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("raptorq-test-vector-verifier");

        bool vectorsMissing = false;
        foreach ((string name, string sha256) in Vectors)
        {
            if (!IsPresentAndValid(Path.Combine(directory, name), sha256))
            {
                vectorsMissing = true;
            }
        }

        if (vectorsMissing)
        {
            DownloadVectors(client, directory);
        }

        string dickensPath = Path.Combine(directory, DickensFileName);
        if (!IsPresentAndValid(dickensPath, DickensSha256))
        {
            Console.WriteLine(FormattableString.Invariant($"Downloading {DickensUrl}"));
            byte[] dickens = Download(client, DickensUrl);
            WriteVerified(dickensPath, dickens, DickensSha256);
        }

        var paths = new List<string>(Vectors.Length);
        foreach ((string name, _) in Vectors)
        {
            paths.Add(Path.Combine(directory, name));
        }

        return paths;
    }

    private static void DownloadVectors(HttpClient client, string directory)
    {
        Console.WriteLine(FormattableString.Invariant($"Downloading {VectorArchiveUrl}"));
        byte[] outerBytes = Download(client, VectorArchiveUrl);

        using var outer = new ZipArchive(new MemoryStream(outerBytes), ZipArchiveMode.Read);
        ZipArchiveEntry nestedEntry = FindEntry(outer, NestedArchiveName);

        using var nestedBytes = new MemoryStream();
        using (Stream nestedStream = nestedEntry.Open())
        {
            nestedStream.CopyTo(nestedBytes);
        }

        nestedBytes.Position = 0;
        using var nested = new ZipArchive(nestedBytes, ZipArchiveMode.Read);

        foreach ((string name, string sha256) in Vectors)
        {
            string path = Path.Combine(directory, name);
            if (File.Exists(path))
            {
                continue; // already checked by IsPresentAndValid
            }

            ZipArchiveEntry entry = FindEntry(nested, name);
            using var contents = new MemoryStream();
            using (Stream entryStream = entry.Open())
            {
                entryStream.CopyTo(contents);
            }

            WriteVerified(path, contents.ToArray(), sha256);
        }
    }

    /// <summary>
    /// Returns false when the file is missing. Throws when it is present with other contents,
    /// rather than overwriting a file this program did not write.
    /// </summary>
    private static bool IsPresentAndValid(string path, string expectedSha256)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        string actual;
        using (FileStream stream = File.OpenRead(path))
        {
            actual = Convert.ToHexString(SHA256.HashData(stream));
        }

        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(FormattableString.Invariant(
                $"'{path}' does not have the expected contents (SHA-256 {actual.ToLowerInvariant()}, expected {expectedSha256}). A common cause is a tool that rewrote its line endings. Delete the file and run again to download it."));
        }

        return true;
    }

    private static void WriteVerified(string path, byte[] contents, string expectedSha256)
    {
        string actual = Convert.ToHexString(SHA256.HashData(contents));
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(FormattableString.Invariant(
                $"The download for '{Path.GetFileName(path)}' does not have the expected contents (SHA-256 {actual.ToLowerInvariant()}, expected {expectedSha256}). Nothing was written."));
        }

        string temporary = path + ".download";
        File.WriteAllBytes(temporary, contents);
        File.Move(temporary, path, overwrite: false);
    }

    private static byte[] Download(HttpClient client, string url)
    {
        return client.GetByteArrayAsync(url).GetAwaiter().GetResult();
    }

    private static ZipArchiveEntry FindEntry(ZipArchive archive, string fileName)
    {
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.Equals(entry.Name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        throw new InvalidDataException(FormattableString.Invariant($"'{fileName}' was not found in the downloaded archive."));
    }
}
