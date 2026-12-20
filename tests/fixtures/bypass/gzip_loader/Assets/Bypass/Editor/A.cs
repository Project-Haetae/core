using System.IO;
using System.IO.Compression;
using System.Reflection;
class A
{
    static void F(Stream s)
    {
        var g = new GZipStream(s, CompressionMode.Decompress);
        var m = new MemoryStream();
        g.CopyTo(m);
        Assembly.Load(m.ToArray());
    }
}