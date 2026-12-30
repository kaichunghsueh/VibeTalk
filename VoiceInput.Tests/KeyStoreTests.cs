using System.Text;
using VoiceInput;

namespace VoiceInput.Tests;

[TestClass]
[DoNotParallelize]
public sealed class KeyStoreTests
{
    [TestInitialize]
    public void UseATemporaryFolder() => KeyStore.Folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void RemoveTheTemporaryFolder()
    {
        if (Directory.Exists(KeyStore.Folder)) Directory.Delete(KeyStore.Folder, true);
    }

    [TestMethod]
    public void RemembersEachServicesKeyEncryptedAndForgetsOnlyTheOneAskedFor()
    {
        Assert.IsNull(KeyStore.Load("gemini"));
        Assert.IsTrue(KeyStore.Delete("gemini"));

        Assert.IsTrue(KeyStore.Save("gemini", " gemini-key "));
        Assert.IsTrue(KeyStore.Save("openai", "openai-key"));
        Assert.AreEqual("gemini-key", KeyStore.Load("gemini"));
        Assert.AreEqual("openai-key", KeyStore.Load("openai"));
        foreach (var file in Directory.GetFiles(KeyStore.Folder))
            Assert.DoesNotContain("-key", Encoding.UTF8.GetString(File.ReadAllBytes(file)));

        Assert.IsTrue(KeyStore.Delete("openai"));
        Assert.IsNull(KeyStore.Load("openai"));
        Assert.AreEqual("gemini-key", KeyStore.Load("gemini"));
    }

    [TestMethod]
    public void KeepsUsingTheKeySavedBeforeThereWasAChoiceOfService()
    {
        KeyStore.Save("gemini", "saved-earlier");
        Assert.IsTrue(File.Exists(Path.Combine(KeyStore.Folder, "key.dat")));
        Assert.AreEqual("gemini", AppSettings.Load().Service);
    }

    [TestMethod]
    public void DamagedFilesFallBackInsteadOfFailing()
    {
        KeyStore.Save("gemini", "test-key");
        File.WriteAllText(Path.Combine(KeyStore.Folder, "key.dat"), "damaged");
        File.WriteAllText(Path.Combine(KeyStore.Folder, "settings.json"), "damaged");
        Assert.IsNull(KeyStore.Load("gemini"));
        Assert.AreEqual(new AppSettings(), AppSettings.Load());

        var chosen = new AppSettings("azure", "eastasia", "cleaner");
        chosen.Save();
        Assert.AreEqual(chosen, AppSettings.Load());
    }
}
