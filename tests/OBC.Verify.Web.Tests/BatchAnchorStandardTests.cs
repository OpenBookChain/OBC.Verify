using System.Security.Cryptography;
using System.Text;
using Solnet.Wallet;
using Xunit;

namespace OBC.Verify.Web.Tests;

/// <summary>
/// Pins the test vectors of standards/v4/README.md (sections 3.2, 4, 5 and 12) with an independent implementation of
/// the leaf, the RFC 6962 tree and the audit path, so the README and publisher implementations can't drift apart.
/// </summary>
public class BatchAnchorStandardTests
{
    [Theory]
    [InlineData(0, "d3165049eab7726424618c2448289fe766214071b862906aab19ee7a7ba4575d")]
    [InlineData(1, "78aed835da477f4a99159be457ea149488466d41a8e140516d7d9f3e61d7f51c")]
    [InlineData(2, "8689061af4ad1de5370ce654fa6c38f121d0cc88f9bd26e3dc4f994d27904cbb")]
    public void Leaf_vectors_hold(int i, string expected)
        => Assert.Equal(expected, Hex(Leaf(Entry(i))));

    [Theory]
    [InlineData(1, "d3165049eab7726424618c2448289fe766214071b862906aab19ee7a7ba4575d")]
    [InlineData(2, "93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b")]
    [InlineData(3, "6b83c5110115da3815f6f920deb23a4ac78b3ae7e31592460c09aedf0e0bbe01")]
    [InlineData(5, "a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31")]
    [InlineData(8, "dbd3cb4289153ebc926983440b96ff5244b0919b328f7f967514b41907d3ca52")]
    public void Root_vectors_hold(int count, string expected)
        => Assert.Equal(expected, Hex(Root(Leaves(count))));

    [Fact]
    public void Section_5_proof_folds_to_its_root()
    {
        var entry = Entry(2);
        Assert.Equal("f998fe06afa0cfbe73e0449dc2b1698309e1b5714960f027b2858312b152c275", entry.H);

        var path = AuditPath(2, Leaves(5));
        Assert.Equal(
            [
                ('r', "7065ee1db5fb84b2109494e3989db13872e37a692dc64c3f9d1e0c903523e037"),
                ('l', "93d37848a5cf30fd8ca6c6160b141657fdb25276314cb258b9b7261ea8dfc74b"),
                ('r', "1d8c435804c0ebded73d4e0e6d2133cbbd4d27ee15e2e58db7f75f357e8e3a18"),
            ],
            path.Select(step => (step.Side, Hex(step.Sibling))));

        Assert.Equal("a01996cd03d25bcb99ab95a9715f282c9158b224688c4dd5436be22a44cbed31", Hex(Fold(Leaf(entry), path)));
    }

    [Fact]
    public void Every_audit_path_folds_to_its_root()
    {
        for (var count = 1; count <= 39; count++)
        {
            var leaves = Leaves(count);
            var root = Root(leaves);
            for (var m = 0; m < count; m++)
            {
                Assert.Equal(root, Fold(leaves[m], AuditPath(m, leaves)));
            }
        }
    }

    [Fact]
    public void Batch_lookup_key_vector_holds()
    {
        var prefix = Encoding.UTF8.GetBytes("obc-batch");
        var publisher = new PublicKey("DPVzN6gC9uQVmD1JEXmnEfG3rStwFGpotVhAoSVAtLM5").KeyBytes;
        var bk = new PublicKey(SHA256.HashData([.. prefix, .. publisher])).Key;

        Assert.Equal("9ng5A32mJMBEegwpvZHfZV3cod9qwx36Vt21hqrg1ceY", bk);
    }

    private sealed record LeafEntry(string D, int N, string H, string P);

    // Section 12: d = doc-{i}, h = SHA-256("h{i}"); every third entry is version 2 with p = SHA-256("p{i}").
    private static LeafEntry Entry(int i) => i % 3 == 0
        ? new LeafEntry($"doc-{i}", 2, Sha($"h{i}"), Sha($"p{i}"))
        : new LeafEntry($"doc-{i}", 1, Sha($"h{i}"), string.Empty);

    private static List<byte[]> Leaves(int count) => Enumerable.Range(0, count).Select(i => Leaf(Entry(i))).ToList();

    // Section 4.1.
    private static byte[] Leaf(LeafEntry e)
        => SHA256.HashData([0x00, .. Encoding.UTF8.GetBytes($"{e.D}\n{e.N}\n{e.H}\n{e.P}")]);

    private static byte[] Node(byte[] left, byte[] right) => SHA256.HashData([0x01, .. left, .. right]);

    private static int Split(int count)
    {
        var k = 1;
        while (k * 2 < count)
        {
            k *= 2;
        }

        return k;
    }

    // Section 4.2 (RFC 6962 MTH).
    private static byte[] Root(List<byte[]> leaves)
    {
        if (leaves.Count == 1)
        {
            return leaves[0];
        }

        var k = Split(leaves.Count);
        return Node(Root(leaves[..k]), Root(leaves[k..]));
    }

    // Section 4.3: siblings from the leaf upwards, with the side each is on.
    private static List<(char Side, byte[] Sibling)> AuditPath(int m, List<byte[]> leaves)
    {
        if (leaves.Count == 1)
        {
            return [];
        }

        var k = Split(leaves.Count);
        return m < k
            ? [.. AuditPath(m, leaves[..k]), ('r', Root(leaves[k..]))]
            : [.. AuditPath(m - k, leaves[k..]), ('l', Root(leaves[..k]))];
    }

    private static byte[] Fold(byte[] leaf, List<(char Side, byte[] Sibling)> path)
        => path.Aggregate(leaf, (node, step) => step.Side == 'l' ? Node(step.Sibling, node) : Node(node, step.Sibling));

    private static string Sha(string value) => Hex(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}
