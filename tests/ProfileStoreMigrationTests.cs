using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenQCY_Desktop.Services;

namespace OpenQCY_Desktop.Tests;

[TestClass]
public sealed class ProfileStoreMigrationTests
{
    [TestMethod]
    public void VersionThreeProfileMigratesStoredLabelsToEnglish()
    {
        var profile = new DeviceProfile
        {
            ProfileVersion = 3,
            SelectedNoiseMode = "Cancelamento",
            SelectedNoiseCancellationMode = "Ambiente ruidoso",
            SelectedEqualizerPreset = "Personalizado",
            LeftDoubleTap = "Reproduzir / pausar",
            RightDoubleTap = "Próxima faixa",
            LeftLongPress = "Modo de ruído",
            RightLongPress = "Assistente",
            DisconnectTimeout = "30 minutos",
        };

        var migrated = ProfileStore.Migrate(profile);

        Assert.AreEqual(4, migrated.ProfileVersion);
        Assert.AreEqual("Noise cancellation", migrated.SelectedNoiseMode);
        Assert.AreEqual("Noisy environment", migrated.SelectedNoiseCancellationMode);
        Assert.AreEqual("Custom", migrated.SelectedEqualizerPreset);
        Assert.AreEqual("Play / pause", migrated.LeftDoubleTap);
        Assert.AreEqual("Next track", migrated.RightDoubleTap);
        Assert.AreEqual("Noise control", migrated.LeftLongPress);
        Assert.AreEqual("Voice assistant", migrated.RightLongPress);
        Assert.AreEqual("30 minutes", migrated.DisconnectTimeout);
    }

    [TestMethod]
    public void SavedEqualizerCurvesSurviveSerialization()
    {
        var profile = new DeviceProfile
        {
            N65EqualizerCurves =
            [
                new SavedEqualizerCurve
                {
                    Name = "Bass",
                    Bands = [new SavedEqualizerBand { Frequency = 64, Gain = 4.5, Q = 0.7, Type = 2 }],
                },
            ],
        };

        var restored = System.Text.Json.JsonSerializer.Deserialize<DeviceProfile>(
            System.Text.Json.JsonSerializer.Serialize(profile));

        Assert.IsNotNull(restored);
        Assert.HasCount(1, restored.N65EqualizerCurves);
        Assert.AreEqual("Bass", restored.N65EqualizerCurves[0].Name);
        Assert.AreEqual(4.5, restored.N65EqualizerCurves[0].Bands[0].Gain);
    }

    [TestMethod]
    public void ProfileWithoutEqualizerCurvesLoadsEmptyLists()
    {
        var restored = System.Text.Json.JsonSerializer.Deserialize<DeviceProfile>("{\"ProfileVersion\":4}");

        Assert.IsNotNull(restored);
        Assert.IsEmpty(restored.N65EqualizerCurves);
        Assert.IsEmpty(restored.N65CustomBands);
        Assert.AreEqual(AppLanguage.Auto, restored.Language);
    }

    [TestMethod]
    public void AppLanguageResolvesAutoAndExplicitPreferences()
    {
        var ptBr = new System.Globalization.CultureInfo("pt-BR");
        var enUs = new System.Globalization.CultureInfo("en-US");

        Assert.IsTrue(AppLanguage.IsPortuguese(AppLanguage.Auto, ptBr));
        Assert.IsFalse(AppLanguage.IsPortuguese(AppLanguage.Auto, enUs));
        Assert.IsTrue(AppLanguage.IsPortuguese(AppLanguage.Portuguese, enUs));
        Assert.IsFalse(AppLanguage.IsPortuguese(AppLanguage.English, ptBr));
        Assert.AreEqual(AppLanguage.Auto, AppLanguage.NormalizePreference("unknown"));
    }

    [TestMethod]
    public void ZeroBluetoothAddressesAreNormalizedToNullDuringMigration()
    {
        var profile = new DeviceProfile
        {
            ProfileVersion = 4,
            KnownBluetoothAddress = 0,
            KnownControlAddress = 0,
            KnownOtherAddress = 0,
        };

        var migrated = ProfileStore.Migrate(profile);

        Assert.IsNull(migrated.KnownBluetoothAddress);
        Assert.IsNull(migrated.KnownControlAddress);
        Assert.IsNull(migrated.KnownOtherAddress);
    }

    [TestMethod]
    public void ProfileStoreAtomicSaveAndCorruptJsonRecoveryWorkCleanly()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"openqcy-profile-{Guid.NewGuid():N}");
        var path = Path.Combine(tempDir, "profile.json");
        try
        {
            var store = new ProfileStore(path);
            store.Save(new DeviceProfile
            {
                ProfileVersion = 4,
                KnownBluetoothAddress = 0x112233445566UL,
                GameModeEnabled = true,
            });

            var loaded = store.Load();
            Assert.IsNotNull(loaded);
            Assert.AreEqual(0x112233445566UL, loaded.KnownBluetoothAddress);
            Assert.IsTrue(loaded.GameModeEnabled);
            Assert.AreEqual(1, Directory.GetFiles(tempDir).Length); // no leftover .tmp files

            File.WriteAllText(path, "{ corrupted json");
            Assert.IsNull(store.Load());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
