// SPDX-License-Identifier: PostgreSQL
using System;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Win32.SafeHandles;
using PlDotNET.Common;

namespace PlDotNET;

// The server secret is independent of the writable cache. Derive a MAC key
// per exact compilation input. A valid image for another slot, function,
// runtime or version of an installed DLL cannot be substituted.
internal sealed class AssemblyCache(string file, byte[] key)
{
    private const int MaxImage = 1024 * 1024;
    private const int Tag = 32;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly Lazy<byte[]> EnvironmentId = new(IdentifyEnvironment);
    private static bool warned;

    private static byte[] IdentifyEnvironment()
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(Environment.Version.ToString());
        writer.Write(RuntimeInformation.RuntimeIdentifier);
        writer.Write(typeof(Engine).Module.ModuleVersionId.ToByteArray());
        writer.Write(typeof(CSharpCompilation).Module.ModuleVersionId.ToByteArray());
        // Inspect compiler references once per backend, without loading them.
        foreach (string path in Engine.ReferencePaths.Value)
        {
            using var pe = new PEReader(File.OpenRead(path));
            var metadata = pe.GetMetadataReader();
            writer.Write(metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToByteArray());
        }
        return SHA256.HashData(data.ToArray());
    }

    internal static AssemblyCache? Open(IntPtr directory, uint id, string function, string handler, byte[]? dll)
    {
        if (directory == IntPtr.Zero) return null;
        try
        {
            string? secret = Environment.GetEnvironmentVariable("PLDOTNET_CACHE_KEY");
            if (secret?.Length != 64 || secret.AsSpan().ContainsAnyExcept("0123456789abcdefABCDEF"))
                throw new InvalidOperationException("set PLDOTNET_CACHE_KEY to 32 random bytes in hex");
            string root = OperatingSystem.IsWindows() ? Marshal.PtrToStringUni(directory)! :
                Marshal.PtrToStringUTF8(directory)!;
            string path = Path.Combine(root, "pldotnet_cache");
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(path); // inherits the cluster ACL
            else
                Directory.CreateDirectory(path, Private | UnixFileMode.UserExecute);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                (!OperatingSystem.IsWindows() && File.GetUnixFileMode(path) != (Private | UnixFileMode.UserExecute)))
                throw new IOException("cache must be a private directory without links");

            using var inputs = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            inputs.AppendData(EnvironmentId.Value);
            inputs.AppendData(BitConverter.GetBytes(id));
            inputs.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(function)));
            inputs.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(handler)));
            if (dll != null) inputs.AppendData(SHA256.HashData(dll));
            var digest = inputs.GetHashAndReset();
            // Fixed 1,024-slot direct mapping. A collision is just a miss.
            int slot = BitConverter.ToUInt16(digest) % 1024;
            return new AssemblyCache(Path.Combine(path, $"{slot:x3}.bin"),
                HMACSHA256.HashData(Convert.FromHexString(secret), digest));
        }
        catch (Exception e)
        {
            Warn(e);
            return null;
        }
    }

    [DllImport("pldotnet")]
    private static extern SafeFileHandle pldotnet_OpenCacheImage([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    internal MemoryStream? Read()
    {
        try
        {
            // Check the directory entry before opening it. In particular a
            // FIFO reports zero length but opening it can block the backend.
            // Recheck the opened file's size below in case a writer replaced it.
            var info = new FileInfo(file);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                info.Length is <= Tag or > MaxImage + Tag ||
                (!OperatingSystem.IsWindows() && info.UnixFileMode != Private))
                return null;
            using var handle = OperatingSystem.IsWindows()
                ? File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                : pldotnet_OpenCacheImage(file);
            if (handle.IsInvalid) return null;
            using var stream = new FileStream(handle, FileAccess.Read);
            long size = stream.Length;
            if (size is <= Tag or > MaxImage + Tag) return null;
            var payload = new byte[size - Tag];
            Span<byte> tag = stackalloc byte[Tag];
            stream.ReadExactly(tag);
            stream.ReadExactly(payload);
            if (!CryptographicOperations.FixedTimeEquals(tag, HMACSHA256.HashData(key, payload)))
                return null;
            Elog.Debug("PL/C# authenticated assembly cache hit");
            // Load exactly the authenticated bytes. Never reopen by filename.
            return new MemoryStream(payload, writable: false);
        }
        catch (Exception e)
        {
            Warn(e);
            return null;
        }
    }

    internal void Write(MemoryStream image)
    {
        if (image.Length > MaxImage) return;
        string temporary = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
            using (var stream = new FileStream(temporary, options))
            {
                var bytes = image.GetBuffer().AsSpan(0, (int)image.Length);
                stream.Write(HMACSHA256.HashData(key, bytes));
                stream.Write(bytes);
            }
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception e)
        {
            Warn(e);
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static void Warn(Exception error)
    {
        if (warned) return;
        warned = true;
        Elog.Warning($"PL/C# assembly cache unavailable, using Roslyn: {error.Message}");
    }
}
