using System.Text;
using VoiceInput;

namespace VoiceInput.Tests;

[TestClass]
public sealed class KeyStoreTests
{
    [TestMethod]
    public void RemembersTheKeyEncryptedAndForgetsItOnRequest()
    {
        KeyStore.FilePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "key.dat");
        try
        {
            Assert.IsNull(KeyStore.Load());
            Assert.IsTrue(KeyStore.Delete());

            Assert.IsTrue(KeyStore.Save(" test-key "));
            Assert.AreEqual("test-key", KeyStore.Load());
            Assert.DoesNotContain("test-key", Encoding.UTF8.GetString(File.ReadAllBytes(KeyStore.FilePath)));

            File.WriteAllText(KeyStore.FilePath, "damaged");
            Assert.IsNull(KeyStore.Load());

            Assert.IsTrue(KeyStore.Delete());
            Assert.IsFalse(File.Exists(KeyStore.FilePath));
        }
        finally
        {
            var folder = Path.GetDirectoryName(KeyStore.FilePath)!;
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}
