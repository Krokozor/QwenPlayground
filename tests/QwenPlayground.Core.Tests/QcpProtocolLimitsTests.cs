using Qcp.Shared;
using QwenPlayground.Core.Qcp;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Пиннинг общих протокольных констант (qcp/shared/QcpProtocolLimits.cs — тот же файл
/// компилируется в QCP-модули). Смысл: харнесс и модуль обязаны иметь ОДИНАКОВЫЕ капы/kinds/
/// mime-теги — расхождение ломает соединение на живой машине (bughunt iter-2 H1: модуль
/// капал кадры на 128 МБ, харнесс отбивал &gt;64 МБ). Значения запинены здесь и в
/// Remote.Module.Tests — careless edit в общий файл роняет тесты на обеих сторонах.
/// </summary>
public class QcpProtocolLimitsTests
{
    [Theory]
    [InlineData("json kind", QcpProtocolLimits.KindJson, (byte)0x01)]
    [InlineData("bin kind", QcpProtocolLimits.KindBin, (byte)0x02)]
    public void FrameKinds(string what, byte actual, byte expected) =>
        Assert.True(actual == expected, $"{what}: expected {expected}, got {actual}");

    [Fact]
    public void HeaderSizeIsFive() => Assert.Equal(5, QcpProtocolLimits.HeaderSize);

    [Fact]
    public void FrameCapIs64Mb() =>
        Assert.Equal(64 * 1024 * 1024, QcpProtocolLimits.MaxFramePayloadBytes);

    /// <summary>QcpFrame отдаёт те же значения, что и общий файл (алиасы, а не копии).</summary>
    [Fact]
    public void QcpFrameAliasesMatchSharedConstants()
    {
        Assert.Equal(QcpProtocolLimits.KindJson, QcpFrame.KindJson);
        Assert.Equal(QcpProtocolLimits.KindBin, QcpFrame.KindBin);
        Assert.Equal(QcpProtocolLimits.HeaderSize, QcpFrame.HeaderSize);
        Assert.Equal(QcpProtocolLimits.MaxFramePayloadBytes, QcpFrame.MaxPayloadBytes);
        Assert.Equal(QcpProtocolLimits.MimePng, QcpFrame.MimePng);
        Assert.Equal(QcpProtocolLimits.MimeGlb, QcpFrame.MimeGlb);
        Assert.Equal(QcpProtocolLimits.MimeObj, QcpFrame.MimeObj);
        Assert.Equal(QcpProtocolLimits.MimeStl, QcpFrame.MimeStl);
        Assert.Equal(QcpProtocolLimits.MimeTxt, QcpFrame.MimeTxt);
        Assert.Equal(QcpProtocolLimits.MimeUnknown, QcpFrame.MimeUnknown);
    }

    /// <summary>
    /// Инвариант хендшейка: токен-гейтнутый модуль отваливается от молчаливого пира РАНЬШЕ,
    /// чем харнесс сдаётся в ожидании capabilities — иначе auth-error кадр не успевает прийти.
    /// </summary>
    [Fact]
    public void AuthTimeoutIsBelowHarnessHandshakeTimeout() =>
        Assert.True(QcpProtocolLimits.ModuleAuthTimeoutSeconds < QcpProtocolLimits.HarnessHandshakeTimeoutSeconds,
            $"module auth timeout ({QcpProtocolLimits.ModuleAuthTimeoutSeconds}s) must be < harness handshake timeout " +
            $"({QcpProtocolLimits.HarnessHandshakeTimeoutSeconds}s)");
}