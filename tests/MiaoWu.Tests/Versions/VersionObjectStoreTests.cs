using System;
using System.IO;
using System.Text;
using MiaoWu.Core.Versions;
using MiaoWu.Infrastructure.Versions;
using Xunit;

namespace MiaoWu.Tests.Versions
{
    public sealed class VersionObjectStoreTests : IDisposable
    {
        private readonly VersionTestWorkspace _workspace = new VersionTestWorkspace();
        private readonly VersionObjectStore _store;

        public VersionObjectStoreTests()
        {
            _store = new VersionObjectStore(_workspace.LibraryPath);
        }

        public void Dispose()
        {
            _workspace.Dispose();
        }

        [Fact]
        public void WritesSameContentOnce()
        {
            byte[] content = Encoding.UTF8.GetBytes("hello 喵悟");

            string first = _store.Write(content);
            string second = _store.Write(content);

            Assert.Equal(first, second);
            Assert.Single(_store.Enumerate());
            Assert.Equal(content, _store.Read(first, content.Length));
        }

        [Fact]
        public void SmallContentIsStoredRaw()
        {
            byte[] content = Encoding.UTF8.GetBytes("short");
            string hash = _store.Write(content);
            string path = VersionStoreLayout.GetObjectPath(_workspace.Root, hash);

            Assert.Equal(VersionObjectStore.CodecRaw, File.ReadAllBytes(path)[0]);
            Assert.Equal(content, _store.Read(hash, content.Length));
        }

        [Fact]
        public void RepetitiveContentIsDeflated()
        {
            var builder = new StringBuilder(4096);
            for (int i = 0; i < 4096; i++)
            {
                builder.Append('a');
            }

            byte[] content = Encoding.UTF8.GetBytes(builder.ToString());
            string hash = _store.Write(content);
            string path = VersionStoreLayout.GetObjectPath(_workspace.Root, hash);
            byte[] stored = File.ReadAllBytes(path);

            Assert.Equal(VersionObjectStore.CodecDeflate, stored[0]);
            Assert.True(stored.Length < content.Length / 2);
            Assert.Equal(content, _store.Read(hash, content.Length));
        }

        [Fact]
        public void EmptyFileRoundTrips()
        {
            string hash = _store.Write(new byte[0]);

            Assert.Empty(_store.Read(hash, 0));
            Assert.Equal(VersionObjectStore.ComputeHash(new byte[0]), hash);
        }

        [Fact]
        public void TamperedObjectIsCorrupt()
        {
            byte[] content = Encoding.UTF8.GetBytes("expected content");
            string hash = _store.Write(content);
            string path = VersionStoreLayout.GetObjectPath(_workspace.Root, hash);
            File.WriteAllBytes(path, new byte[] { VersionObjectStore.CodecRaw, (byte)'x' });

            VersionStoreException exception = Assert.Throws<VersionStoreException>(
                () => _store.Read(hash, content.Length));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void UnknownCodecIsCorrupt()
        {
            byte[] content = Encoding.UTF8.GetBytes("abc");
            string hash = VersionObjectStore.ComputeHash(content);
            string path = VersionStoreLayout.GetObjectPath(_workspace.Root, hash);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, new byte[] { 0x7f, 1, 2, 3 });

            VersionStoreException exception = Assert.Throws<VersionStoreException>(
                () => _store.Read(hash, content.Length));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void MissingObjectIsCorrupt()
        {
            string hash = VersionObjectStore.ComputeHash(Encoding.UTF8.GetBytes("gone"));

            VersionStoreException exception = Assert.Throws<VersionStoreException>(
                () => _store.Read(hash, 4));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void DeclaredSizeLimitRejectsDecompressionBomb()
        {
            var builder = new StringBuilder(4096);
            for (int i = 0; i < 4096; i++)
            {
                builder.Append('b');
            }

            byte[] content = Encoding.UTF8.GetBytes(builder.ToString());
            string hash = _store.Write(content);

            VersionStoreException exception = Assert.Throws<VersionStoreException>(
                () => _store.Read(hash, 10));
            Assert.Equal(VersionErrorKind.Corrupt, exception.Kind);
        }

        [Fact]
        public void CleanTempRemovesLeftovers()
        {
            Directory.CreateDirectory(_store.TempDirectory);
            string temp = Path.Combine(_store.TempDirectory, "leftover.tmp");
            File.WriteAllText(temp, "x");

            Assert.Equal(1, _store.CleanTemp());
            Assert.False(File.Exists(temp));
        }
    }
}
