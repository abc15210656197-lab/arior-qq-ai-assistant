using System.IO;
using System.IO.Compression;

namespace QqAiAssistant.App.Services.LocalAi;

/// <summary>Offline scalar weights for the BMP Unified Ideographs.</summary>
internal static class FullReadHanTokenWeights
{
    internal const int FirstScalar = 0x4e00;
    internal const int LastScalar = 0x9fff;
    private static readonly byte[] Packed = Load();

    internal static double Estimate(int scalar)
    {
        var offset = scalar - FirstScalar;
        var weight = Packed[offset / 4] >> (2 * (offset % 4)) & 3;
        return weight == 0 ? 0.75 : weight;
    }

    // Derived scalar counts only. Contains no BPE tokens or vocabulary strings.
    // Reproduce with the MIT-licensed OpenAI tiktoken 0.12.0 (https://github.com/openai/tiktoken/blob/0.12.0/LICENSE)
    // o200k_base vocabulary SHA-256: 446a9538cb6c348e3516120d7c08b09f57c36495e2acfffe59a5bf8b0cfb1a2d
    // For each scalar in order, use len(encoding.encode_ordinary(chr(scalar))); use 0 for a single token with rank < 80000.
    // Pack four counts per byte, lowest scalar in the lowest two bits, then zlib.compress(packed, 9) and Base64.
    // Only the common one-token scalars receive the 0.75 typical-text weight for multi-character merges.
    private static byte[] Load()
    {
        var packed = new byte[(LastScalar - FirstScalar + 1) / 4];
        using var compressed = new MemoryStream(Convert.FromBase64String(CompressedWeights));
        using var stream = new ZLibStream(compressed, CompressionMode.Decompress);
        stream.ReadExactly(packed);
        return packed;
    }

    private const string CompressedWeights = """
        eNqVWM1uG8kRtoSFIM/RQIA1T8zAS5D1FM6eZJ4CnwKdHCIQpH6JyIRBDPvkJRKC6tOwQDW66yXyRrnkuIG1VdU9fzS5QQY2OZzp
        rt+vvqrWGC6WUK1r+rrGanexNDiuwsNzWVuiMZGzdnyzrAuLP06+WLJQY7Eyn2uC2gVXACLZO4THSagIYoiBLF3OsAz35AmI/1n+
        JMC/GjKEBKPgSO6QyHpeLO9WhOCDrHM73mH4VeC1RG/53vO3/ojBGLmnSXqWn8fmXmQRTH4Z4y+R78t39fjV9EDLp9pRGQKvvC6B
        gvUzXucPTzQJ9BpjYWkFrzDWJYXimpxxqOJnW7Byozqh4ADRR/LJOsSJC6rUqGlFY9AVjaEqRhdr+mqAxveR7HLC2p6AnBgKMKcf
        HvF1IHgsptcFf4evj/uJuaViOqX4iVeteZ2Ekd95U7OKQE5k77LHAfV7Y73LWpMp2QqrASda2fxSVsWDBJcKfdJsS9EkEZO2cCxN
        JzLQ+QvsDZvwl2CX5KasMgJHlvjO7cCZGgrvnctKYLBTwsd68sMlZSs1pXjI9yG2NsmnMd42ifamtcFV8jXFkn2dOri0GLb8+G/G
        v07QgA81WghknIaK/5f8yXkJkgyVZxYq7z42KEsG2fQNPWQl23HbIg57lg+v8NPBwBo1jGX56Z6genURwPGzK05vuBUMuwe25c83
        m5sPV7hjpEWRuH7/BQvgG8tiDTZaGEuePLvegl21BjvIp14v6fqWv19+7d3LlZct/SUnLxi69EGizRrh5wcXPGHnWlFN30FlAcZ0
        T1zrKR6+A8/c0k1gvC0iCFr8ZJn2SXE7pD3dxbqehjWj39PWmhkX0EaI4RAi+8R6/F6Wbgl96XLAgSp1CiF5liJwb3f5pxMLmGhU
        QoYINCDj75kus+Y0gu1Rvjii8JXphpmO1m8f2A/YvPH8CZP47LCQSoQyPLmaqcizSxvE2/WMPdlz9OjtksMiEhdeQuIaaIAiyEic
        DlFuVmWV33pgqpQ9nkIbSnH5Wff/2FR0wo+83MqLSJv0nAMr6wZZVxOYa8uCMDwgI+eWd4RDyCFVniyZVGuPHDZ+tnuzf+bCJS7T
        CrgeAwYmKlqLrbeK+FjEJ6tx9HONlOsFVCu1CocPUxqzt8CFdf1O+Pza+TmT1gxZ3l6gIEwC9qAG28Qx08ifbNJdZOFgDEphyUuo
        w8iF6LPJssVj9s9GE3NEXHK+KUtGxHGqM3A81XZAkU24259CLNpkFkNahI4bh9dReb00ifgTiEEMImYvkXD1iDR6EDGjLleCXU9v
        7AE6FawQpxIGMStwL0IlzVpL3eIdw8I5NBsWAlQajAwDDtiKMXrPd6nLGiuyGakWuW0ZibJdOZJORzWLu2MbDkyDHeplH2oNRqX9
        Z8JZGxfb8sw8Ni2kx4KSZ4xKoUaJWsqnz/NRXtKqHzfMHv9eVxn2CbiLqAjInUTuP8csQUCKA/mOUmfRkmZHZwMsQGODSWgyNBgb
        0lX/zBpBRoUJbY0gcqBi1rQFGVVSg4whKRD6G9kePXfsMuXS0JaMsGu0pziIcAu2M8TE760yQ2ntrXF95t/NCpb4qnybWYVF41wq
        Vtegeg+y5UlaIB315KPK6akpHun6yCbuup/nU2BbeUQJFmWMYoF5U2gobfK96GF00ItZjOt2tOmmjoTTKj/d+va1Df6MuGxilZ1Y
        Mg82kyP0ynrLkysuJYNOkqZ12ODUTmSt6zUI7n2Y0OK7p5rLeZBumAtKOE4HNtW9IF+Zll5C3oKZyiL4E8gbTBHYaVJdMrKIu67d
        s+1W8GTHs8OKSdwYGZpZoeZAiG3rmlW25TqJhNNCCcdhtP1YH+dtXdjZ6O4wgetQln4/5lCijnwiUPkCKQFO8OZ0AHWJQq1mJKXD
        S+9upy+GzR9ZSjR9rIsHFe/hSRx0wBakEe49k5xjXSSDwE6luaBlj7kQMPsUsxMPhKMjsPjYRs56EGKD6HkUm4ve0KFFl8yNdbZL
        z8MiSZ7oDLrsOK2LYIrDTg8p6SQjAUiDgaEttLYEDVv6FVU+xtz0vTaDRZ+9MiTcCYx8j5+jubRx2LnYB/DJ8slePPsU+ZSuY2Ie
        9K7GpniOTF5e/vWfE/Nnew2GU750XGD/Jxg6BtTJIxUOo04GseekMeD5DpLOg+h4NhQkMiZllHms6jTaZ8N3VLlmrrqjHCMGlCS+
        TD94jJEDpa2fNKdwVLlqox9mIuqaCKlsFS6hvqyoKurqM8+6FvnkVPrpa1tyFzeqICaetk3GbZNLtemZ9jylzWKEJrK2P9eUVxf3
        C/pUy/RxT7vCrnkKCX9QqmqTDima3OTENQ6z77eY7ckodgFucm59j7y8aVc4QxnKGUXXHACEpaeSS9lwaP9Jmy++jLYO4/c8WrAF
        Ht+7DTyFJUy1pB6Cg9EKfuJi834lzoSYh1stRdMZIITi6VT+sWueyR7bdxPsK/y9wSMO7+P/GlS6BcaeL8qzbfD8M+if7uVvEU6g
        v+g2sGPOHjzoMO1ddhN6AkF63EQf2WGGWehu6bgNpj92yBJHxT8Y3I9hr+0sbCh+dKJjFNLxLjHco7CCd7fSnvmoGvQo0wzkaRmf
        /bgRY56X//7rcf2b5pDEtx+3MVOgkm/Us0XMJ9vlparB21D3JkfBQZH6WCqFcDqG29BwstXOG08z54lpKBkYnp2qCF7IIsZOQzg7
        xQYn00JwZ+Hy8v9d/8XB+SV+h61v6Yx/fJ09/w+X/LvhY7NIEk1/No5NJIweurRfMxLspvnLQ86HaS0zrbGuQ5rvB/3byzfV3Bj1
        G2WnkpE=
        """;
}
