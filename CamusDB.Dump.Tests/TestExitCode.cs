using NUnit.Framework;
using System.Reflection;

namespace CamusDB.Dump.Tests;

/// <summary>
/// A script reads the exit code to know if the tool failed. A request for the help or the version is not a
/// failure, and arguments that the parser rejects are.
/// </summary>
public sealed class TestExitCode
{
    [TestCase("--help", 0)]
    [TestCase("--version", 0)]
    [TestCase("--no-such-option", 1)]
    [TestCase("--batch=text", 1)]
    public void ArgumentsThatStopBeforeTheDump(string argument, int expected)
    {
        MethodInfo main = Assembly.Load("CamusDB.Dump").EntryPoint!;

        Assert.That(main.Invoke(null, [new[] { argument }]), Is.EqualTo(expected));
    }
}
