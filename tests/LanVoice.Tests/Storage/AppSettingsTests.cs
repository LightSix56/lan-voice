using LanVoice.Core.Storage;

namespace LanVoice.Tests.Storage;

public class AppSettingsTests
{
    [Fact]
    public void SaveAndLoad_RoundTripsInTempPathAndHandlesMissingFile()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"lanvoice-test-{Guid.NewGuid():N}.json");
        try
        {
            var missing = AppSettingsStore.Load(tempFile);
            Assert.Equal(7777, missing.Port);
            Assert.Equal(15, missing.VadThresholdPercent);

            var saved = new AppSettings
            {
                Nickname = "Игрок1",
                LastHostAddress = "26.10.20.30:7777",
                Port = 7788,
                InputDeviceId = "mic-id",
                OutputDeviceId = "spk-id",
                VadThresholdPercent = 28
            };
            AppSettingsStore.Save(saved, tempFile);

            var reloaded = AppSettingsStore.Load(tempFile);
            Assert.Equal("Игрок1", reloaded.Nickname);
            Assert.Equal("26.10.20.30:7777", reloaded.LastHostAddress);
            Assert.Equal(7788, reloaded.Port);
            Assert.Equal("mic-id", reloaded.InputDeviceId);
            Assert.Equal("spk-id", reloaded.OutputDeviceId);
            Assert.Equal(28, reloaded.VadThresholdPercent);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void Save_DoesNotThrow_WhenTargetPathIsUnwritable()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lanvoice-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var settings = new AppSettings { Nickname = "TestUser", Port = 7777 };
            var ex = Record.Exception(() => AppSettingsStore.Save(settings, tempDir));
            Assert.Null(ex);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
