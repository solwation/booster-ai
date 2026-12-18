using System.Reflection;
using BoosterAI;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: Xunit.TestFramework("BoosterAI.Tests.LanguageGuardFramework", "BoosterAI.Tests")]

namespace BoosterAI.Tests;

/// <summary>
/// The UI language (<see cref="Loc"/>) is global, so a test that changes it and does not change it back makes later tests
/// read the other language's texts (#508). This test framework is xUnit's own with one check: after each test, including
/// its class's constructor and Dispose, the language must be what it was before the constructor ran. A test that leaves it
/// changed fails with that message, and the language is set back so the next test is not affected. Tests set a language for
/// their whole class in the constructor and restore it in Dispose, or set it for a part with <see cref="TestLanguage.Use"/>.
/// </summary>
public sealed class LanguageGuardFramework(IMessageSink sink) : XunitTestFramework(sink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName name, ISourceInformationProvider source, IMessageSink sink)
        : XunitTestFrameworkExecutor(name, source, sink)
    {
        protected override async void RunTestCases(IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions)
        {
            // Before any test, on no test's thread (#526); creating the App here sets the language, which no test asked for.
            using (TestLanguage.Use(Loc.Language)) UiSession.RegisterProperties();
            using var runner = new AssemblyRunner(TestAssembly, testCases, DiagnosticMessageSink, executionMessageSink, executionOptions);
            await runner.RunAsync();
        }
    }

    private sealed class AssemblyRunner(ITestAssembly assembly, IEnumerable<IXunitTestCase> cases, IMessageSink diagnostics, IMessageSink execution, ITestFrameworkExecutionOptions options)
        : XunitTestAssemblyRunner(assembly, cases, diagnostics, execution, options)
    {
        protected override Task<RunSummary> RunTestCollectionAsync(IMessageBus bus, ITestCollection collection, IEnumerable<IXunitTestCase> cases, CancellationTokenSource cts) =>
            new CollectionRunner(collection, cases, DiagnosticMessageSink, bus, TestCaseOrderer, new ExceptionAggregator(Aggregator), cts).RunAsync();
    }

    private sealed class CollectionRunner(ITestCollection collection, IEnumerable<IXunitTestCase> cases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer, ExceptionAggregator aggregator, CancellationTokenSource cts)
        : XunitTestCollectionRunner(collection, cases, diagnostics, bus, orderer, aggregator, cts)
    {
        protected override Task<RunSummary> RunTestClassAsync(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> cases) =>
            new ClassRunner(testClass, @class, cases, DiagnosticMessageSink, MessageBus, TestCaseOrderer, new ExceptionAggregator(Aggregator), CancellationTokenSource, CollectionFixtureMappings).RunAsync();
    }

    private sealed class ClassRunner(ITestClass testClass, IReflectionTypeInfo @class, IEnumerable<IXunitTestCase> cases, IMessageSink diagnostics, IMessageBus bus, ITestCaseOrderer orderer, ExceptionAggregator aggregator, CancellationTokenSource cts, IDictionary<Type, object> collectionFixtures)
        : XunitTestClassRunner(testClass, @class, cases, diagnostics, bus, orderer, aggregator, cts, collectionFixtures)
    {
        protected override Task<RunSummary> RunTestMethodAsync(ITestMethod testMethod, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> cases, object[] constructorArguments) =>
            new MethodRunner(testMethod, Class, method, cases, DiagnosticMessageSink, MessageBus, new ExceptionAggregator(Aggregator), CancellationTokenSource, constructorArguments).RunAsync();
    }

    private sealed class MethodRunner(ITestMethod testMethod, IReflectionTypeInfo @class, IReflectionMethodInfo method, IEnumerable<IXunitTestCase> cases, IMessageSink diagnostics, IMessageBus bus, ExceptionAggregator aggregator, CancellationTokenSource cts, object[] constructorArguments)
        : XunitTestMethodRunner(testMethod, @class, method, cases, diagnostics, bus, aggregator, cts, constructorArguments)
    {
        private readonly IMessageSink _diagnostics = diagnostics;
        private readonly object[] _constructorArguments = constructorArguments;

        protected override Task<RunSummary> RunTestCaseAsync(IXunitTestCase testCase) => testCase switch
        {
            XunitTheoryTestCase theory => new TheoryCaseRunner(theory, theory.DisplayName, theory.SkipReason, _constructorArguments, _diagnostics, MessageBus,
                new ExceptionAggregator(Aggregator), CancellationTokenSource).RunAsync(),
            // Only xUnit's own fact and data-row cases; anything else (an execution error, for one) runs as it would.
            _ when testCase.GetType() == typeof(XunitTestCase) => new CaseRunner(testCase, testCase.DisplayName, testCase.SkipReason, _constructorArguments,
                testCase.TestMethodArguments, MessageBus, new ExceptionAggregator(Aggregator), CancellationTokenSource).RunAsync(),
            _ => base.RunTestCaseAsync(testCase),
        };
    }

    private sealed class CaseRunner(IXunitTestCase testCase, string displayName, string skipReason, object[] constructorArguments, object[] testMethodArguments, IMessageBus bus, ExceptionAggregator aggregator, CancellationTokenSource cts)
        : XunitTestCaseRunner(testCase, displayName, skipReason, constructorArguments, testMethodArguments, bus, aggregator, cts)
    {
        protected override XunitTestRunner CreateTestRunner(ITest test, IMessageBus messageBus, Type testClass, object[] constructorArguments, MethodInfo testMethod,
            object[] testMethodArguments, string skipReason, IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource) =>
            new TestRunner(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments, skipReason, beforeAfterAttributes, aggregator, cancellationTokenSource);
    }

    private sealed class TheoryCaseRunner(IXunitTestCase testCase, string displayName, string skipReason, object[] constructorArguments, IMessageSink diagnostics, IMessageBus bus, ExceptionAggregator aggregator, CancellationTokenSource cts)
        : XunitTheoryTestCaseRunner(testCase, displayName, skipReason, constructorArguments, diagnostics, bus, aggregator, cts)
    {
        protected override XunitTestRunner CreateTestRunner(ITest test, IMessageBus messageBus, Type testClass, object[] constructorArguments, MethodInfo testMethod,
            object[] testMethodArguments, string skipReason, IReadOnlyList<BeforeAfterTestAttribute> beforeAfterAttributes, ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource) =>
            new TestRunner(test, messageBus, testClass, constructorArguments, testMethod, testMethodArguments, skipReason, beforeAfterAttributes, aggregator, cancellationTokenSource);
    }

    private sealed class TestRunner(ITest test, IMessageBus bus, Type testClass, object[] constructorArguments, MethodInfo testMethod, object[] testMethodArguments, string skipReason, IReadOnlyList<BeforeAfterTestAttribute> beforeAfter, ExceptionAggregator aggregator, CancellationTokenSource cts)
        : XunitTestRunner(test, bus, testClass, constructorArguments, testMethod, testMethodArguments, skipReason, beforeAfter, aggregator, cts)
    {
        protected override async Task<decimal> InvokeTestMethodAsync(ExceptionAggregator aggregator)
        {
            var before = Loc.Language;
            var time = await base.InvokeTestMethodAsync(aggregator);
            var after = Loc.Language;
            if (after != before)
            {
                Loc.Use(before);
                aggregator.Add(new LanguageLeakException(before, after));
            }
            return time;
        }
    }
}

/// <summary>A test ended with another UI language than it started with (#508).</summary>
public sealed class LanguageLeakException(string before, string after) : Exception(
    $"The test changed the UI language from \"{before}\" to \"{after}\" and did not set it back (#508). Set it in the constructor and " +
    $"restore it in Dispose, or use TestLanguage.Use(...) in a using block.");

/// <summary>Sets the UI language for a part of a test and restores the earlier one when disposed (#508).</summary>
internal static class TestLanguage
{
    public static IDisposable Use(string language)
    {
        var previous = Loc.Language;
        Loc.Use(language);
        return new Restore(previous);
    }

    private sealed class Restore(string previous) : IDisposable
    {
        public void Dispose() => Loc.Use(previous);
    }
}
