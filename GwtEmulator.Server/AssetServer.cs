using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace GwtEmulator.Server;

// Serves the real game's AssetBundles folder over HTTP at /AssetBundles/...,
// plus /client-patch/manifest.json & /client-patch/files/... so remote friends
// automatically receive the exact same client mod files (GwtCustomTanks.dll,
// patched Assembly-CSharp.dll, custom meshes/icons) as the host.
public class AssetServer
{
    private readonly int _port;
    private readonly string _rootDir;
    private readonly string? _gameRootDir;
    private TcpListener? _listener;
    private bool _running;

    private sealed record CachedHash(long Size, long MtimeTicks, string Sha256);
    private readonly ConcurrentDictionary<string, CachedHash> _hashCache = new(StringComparer.OrdinalIgnoreCase);

    public AssetServer(int port, string rootDir)
    {
        _port = port;
        _rootDir = Path.GetFullPath(rootDir);
        _gameRootDir = Directory.GetParent(_rootDir)?.FullName;
    }

    public void Start()
    {
        if (!Directory.Exists(_rootDir))
        {
            Console.WriteLine($"[Asset] WARNING: AssetBundles directory not found: {_rootDir}");
            Console.WriteLine("[Asset] Tank models will still render without skins until this path is fixed.");
        }

        _running = true;
        _listener = new TcpListener(IPAddress.Any, _port);
        _listener.Start();
        Console.WriteLine($"[Asset] Serving '{_rootDir}' on http://0.0.0.0:{_port}/AssetBundles/ (all interfaces)");
        Task.Run(() => ListenLoop());
    }

    public void Stop()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
    }

    private async Task ListenLoop()
    {
        while (_running)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync();
                _ = Task.Run(() => HandleClient(client));
            }
            catch (ObjectDisposedException) { break; }
            catch (InvalidOperationException) { break; }
        }
    }

    private async Task HandleClient(TcpClient client)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            try
            {
                var reader = new StreamReader(stream, Encoding.UTF8);
                string? requestLine = await reader.ReadLineAsync();
                if (string.IsNullOrEmpty(requestLine)) return;

                // Drain headers (we don't need any of them for a GET file server).
                string? headerLine;
                while (!string.IsNullOrEmpty(headerLine = await reader.ReadLineAsync())) { }

                var parts = requestLine.Split(' ');
                string path = parts.Length > 1 ? parts[1] : "/";
                int qIdx = path.IndexOf('?');
                if (qIdx >= 0) path = path.Substring(0, qIdx);

                Console.WriteLine($"[Asset] GET {path}");
                await ServeFile(stream, path);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Asset] Error handling request: {ex.Message}");
            }
        }
    }

    private async Task ServeFile(NetworkStream stream, string urlPath)
    {
        if (urlPath.Equals("/client-patch/manifest.json", StringComparison.OrdinalIgnoreCase))
        {
            await ServeClientPatchManifest(stream);
            return;
        }
        const string patchFilesPrefix = "/client-patch/files/";
        if (urlPath.StartsWith(patchFilesPrefix, StringComparison.OrdinalIgnoreCase))
        {
            string relPatch = Uri.UnescapeDataString(urlPath.Substring(patchFilesPrefix.Length)).TrimStart('/');
            await ServeClientPatchFile(stream, relPatch);
            return;
        }

        const string prefix = "/AssetBundles/";
        if (!urlPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            await WriteResponse(stream, 404, "text/plain", Encoding.UTF8.GetBytes("404 Not Found"));
            return;
        }

        string relative = Uri.UnescapeDataString(urlPath.Substring(prefix.Length));
        // Basic traversal guard: resolve and verify the final path still sits under _rootDir.
        string fullPath = Path.GetFullPath(Path.Combine(_rootDir, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(_rootDir, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullPath))
        {
            Console.WriteLine($"[Asset] 404: {relative}");
            await WriteResponse(stream, 404, "text/plain", Encoding.UTF8.GetBytes("404 Not Found"));
            return;
        }

        byte[] body = await File.ReadAllBytesAsync(fullPath);
        await WriteResponse(stream, 200, "application/octet-stream", body);
    }

    private List<(string relPath, string fullPath)> EnumerateClientPatchFiles()
    {
        var list = new List<(string, string)>();
        if (string.IsNullOrEmpty(_gameRootDir) || !Directory.Exists(_gameRootDir))
            return list;

        string customDll = Path.Combine(_gameRootDir, "Tank_Data", "Managed", "GwtCustomTanks.dll");
        if (File.Exists(customDll))
        {
            list.Add(("Tank_Data/Managed/GwtCustomTanks.dll", customDll));
            string asmDll = Path.Combine(_gameRootDir, "Tank_Data", "Managed", "Assembly-CSharp.dll");
            if (File.Exists(asmDll))
                list.Add(("Tank_Data/Managed/Assembly-CSharp.dll", asmDll));
        }

        string customDir = Path.Combine(_rootDir, "custom");
        if (Directory.Exists(customDir))
        {
            foreach (var f in Directory.GetFiles(customDir, "*", SearchOption.TopDirectoryOnly))
            {
                string name = Path.GetFileName(f);
                if (name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(($"AssetBundles/custom/{name}", f));
            }
        }
        return list;
    }

    private string GetCachedSha256(string fullPath, long size, long mtimeTicks)
    {
        if (_hashCache.TryGetValue(fullPath, out var cached)
            && cached.Size == size
            && cached.MtimeTicks == mtimeTicks)
            return cached.Sha256;

        using var sha = SHA256.Create();
        using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        string hex = Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        _hashCache[fullPath] = new CachedHash(size, mtimeTicks, hex);
        return hex;
    }

    private async Task ServeClientPatchManifest(NetworkStream stream)
    {
        var entries = new List<object>();
        foreach (var (rel, full) in EnumerateClientPatchFiles())
        {
            try
            {
                var fi = new FileInfo(full);
                string hash = GetCachedSha256(full, fi.Length, fi.LastWriteTimeUtc.Ticks);
                entries.Add(new { path = rel, size = fi.Length, sha256 = hash });
            }
            catch { }
        }
        byte[] json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { files = entries }));
        await WriteResponse(stream, 200, "application/json; charset=utf-8", json);
    }

    private async Task ServeClientPatchFile(NetworkStream stream, string relPatch)
    {
        string norm = relPatch.Replace('\\', '/');
        foreach (var (rel, full) in EnumerateClientPatchFiles())
        {
            if (rel.Equals(norm, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
            {
                byte[] body = await File.ReadAllBytesAsync(full);
                await WriteResponse(stream, 200, "application/octet-stream", body);
                return;
            }
        }
        await WriteResponse(stream, 404, "text/plain", Encoding.UTF8.GetBytes("404 Not Found"));
    }

    private static async Task WriteResponse(NetworkStream stream, int statusCode, string contentType, byte[] body)
    {
        string statusText = statusCode == 200 ? "OK" : "Not Found";
        string header = $"HTTP/1.1 {statusCode} {statusText}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\nAccess-Control-Allow-Origin: *\r\n\r\n";
        byte[] headerBytes = Encoding.ASCII.GetBytes(header);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
        await stream.WriteAsync(body, 0, body.Length);
        await stream.FlushAsync();
    }
}
