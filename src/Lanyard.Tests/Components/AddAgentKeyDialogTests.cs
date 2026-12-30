using System.Reflection;
using Lanyard.App.Components.Accounts;
using Lanyard.Application.Services.Agents;
using Lanyard.Infrastructure.DTO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;

namespace Lanyard.Tests.Components;

[TestClass]
public class AddAgentKeyDialogTests
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    // Both clicks of a double-click can arrive before the button is drawn as disabled.
    [TestMethod]
    public async Task ADoubleClick_MakesOneKey()
    {
        TaskCompletionSource<Result<IssuedAgentAccessKey>> made = new();
        Mock<IAgentAccessKeyService> keys = new();
        keys.Setup(x => x.CreateMyKeyAsync("Laptop", true, 90)).Returns(made.Task);
        AddAgentKeyDialog dialog = new() { Dialog = null! };
        typeof(AddAgentKeyDialog).GetProperty("_agentAccessKeyService", Hidden)!.SetValue(dialog, keys.Object);
        typeof(AddAgentKeyDialog).GetField("name", Hidden)!.SetValue(dialog, "Laptop");
        MethodInfo create = typeof(AddAgentKeyDialog).GetMethod("CreateAsync", Hidden)!;

        Task first = (Task)create.Invoke(dialog, null)!;
        Task second = (Task)create.Invoke(dialog, null)!;
        made.SetResult(Result<IssuedAgentAccessKey>.Ok(new IssuedAgentAccessKey(Guid.NewGuid(), "token", DateTime.UtcNow)));
        await Task.WhenAll(first, second);

        keys.Verify(x => x.CreateMyKeyAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<int>()), Times.Once);
        Assert.AreEqual("token", typeof(AddAgentKeyDialog).GetField("token", Hidden)!.GetValue(dialog));
    }
}
