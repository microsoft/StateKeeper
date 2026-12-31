// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

namespace Microsoft.StateKeeper.Analyzers.Tests;

[TestClass]
public sealed class HandleDisposalAnalyzerTests
{
    private const string HarnessHeader = """
        #nullable enable
        using System;
        using System.Collections.Concurrent;
        using System.Collections.Generic;
        using System.Collections.Immutable;
        using System.Diagnostics.CodeAnalysis;
        using System.IO;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.StateKeeper;

        public readonly struct ThrowingBoolWrapper
        {
            public static implicit operator ThrowingBoolWrapper(bool value) => throw new InvalidOperationException();
        }

        public class TestClass
        {
            private readonly AsyncLock<List<string>> asyncLock = new(new List<string>());
            private readonly AsyncLock<List<string>> otherLock = new(new List<string>());
            private readonly RWAsyncLock<List<string>, IReadOnlyList<string>> rwLock = new(new List<string>(), list => list.AsReadOnly());
            private readonly PriorityAsyncLock<List<string>, int> priorityLock = new(new List<string>());
            private StateHandle<List<string>>? storedHandle;
            private StateHandle<List<string>>? HandleProp { get; set; }

            private static void DoWork() { }
            private static bool CheckCondition() => true;
            private static IDisposable GetDisposable() => new MemoryStream();
            private static void AcceptHandle(StateHandle<List<string>> handle) { _ = handle.State; }
            private StateHandle<List<string>> AcquireSync() => throw new NotImplementedException();
            private bool UnannotatedTryAcquire(out StateHandle<List<string>>? handle) => this.asyncLock.TryAcquire(out handle);

        """;

    private const string HarnessFooter = """
        }
        """;

    private static Task VerifyAsync(string memberCode, string? expectedMessageSubstring = null)
    {
        return AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            HarnessHeader + memberCode + "\n" + HarnessFooter,
            expectedMessageSubstring: expectedMessageSubstring);
    }

    // =========================================================================
    // Allowed patterns: 'using' declarations and statements
    // =========================================================================

    [TestMethod]
    public async Task UsingDeclaration_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    using var handle = await this.asyncLock.AcquireAsync(ct);
                    handle.State.Add("a");
                }
            """);
    }

    [TestMethod]
    public async Task UsingDeclaration_WithSafeTaskAdapters_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(bool flag, CancellationToken ct)
                {
                    using var h1 = await this.asyncLock.AcquireAsync(ct).ConfigureAwait(false);
                    using var h2 = await this.otherLock.AcquireAsync(ct).AsTask();
                    using var h3 = await this.rwLock.AcquireReaderAsync(ct).AsTask().ConfigureAwait(false);
                    using var h4 = await this.priorityLock.AcquireAsync(1, ct).ConfigureAwait(true);
                    const bool capture = false;
                    using var h5 = await (flag
                        ? this.asyncLock.AcquireAsync(ct)
                        : this.otherLock.AcquireAsync(ct)).ConfigureAwait(capture);
                }
            """);
    }

    [TestMethod]
    public async Task UsingStatementWithDeclaration_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    using (var handle = await this.rwLock.AcquireWriterAsync(ct))
                    {
                        handle.State.Add("a");
                    }
                }
            """);
    }

    [TestMethod]
    public async Task UsingStatementWithExpression_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    using (await this.asyncLock.AcquireAsync(ct))
                    {
                        DoWork();
                    }
                }
            """);
    }

    [TestMethod]
    public async Task UsingWithExplicitIDisposableType_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    using IDisposable handle = await this.asyncLock.AcquireAsync(ct);
                    DoWork();
                }
            """);
    }

    [TestMethod]
    public async Task UsingWithTernarySwitchAndConditionalAccess_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(bool useFirst, int mode, TestClass? optionalHelper, AsyncLock<List<string>>? optionalLock, CancellationToken ct)
                {
                    using var h1 = useFirst
                        ? await this.asyncLock.AcquireAsync(ct)
                        : await this.otherLock.AcquireAsync(ct);

                    using var h2 = mode switch
                    {
                        0 => await this.asyncLock.AcquireAsync(ct),
                        _ => await this.otherLock.AcquireAsync(ct),
                    };

                    using var h3 = await (optionalLock?.AcquireAsync(ct) ?? this.asyncLock.AcquireAsync(ct));
                    using var h4 = optionalHelper?.AcquireSync();
                }
            """);
    }

    [TestMethod]
    public async Task PassingOwnedHandleToHelper_IsAllowed()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    using var handle = await this.asyncLock.AcquireAsync(ct);
                    AcceptHandle(handle);
                }
            """);
    }

    // =========================================================================
    // Allowed patterns: TryAcquire and [MaybeNullWhen(false)]
    // =========================================================================

    [TestMethod]
    public async Task TryAcquire_PositiveIf_WithUsingStatementOrDeclaration_IsAllowed()
    {
        await VerifyAsync("""
                public void M()
                {
                    if (this.asyncLock.TryAcquire(out var h1))
                    {
                        using (h1)
                        {
                            h1.State.Add("a");
                        }
                    }

                    if (this.asyncLock.TryAcquire(out var h2))
                    {
                        using var _ = h2;
                        h2.State.Add("b");
                    }

                    if (this.asyncLock.TryAcquire(out var h3))
                    {
                        using (var lease = h3)
                        {
                            lease.State.Add("c");
                        }
                    }

                    StateHandle<List<string>>? h4;
                    if (this.asyncLock.TryAcquire(out h4))
                    {
                        using (h4)
                        {
                            h4.State.Add("d");
                        }
                    }

                    if (this.asyncLock.TryAcquire(out var h5))
                        using (h5) h5.State.Add("e");
                }
            """);
    }

    [TestMethod]
    public async Task TryAcquire_PositiveIf_WithLeftHandAnd_IsAllowed()
    {
        await VerifyAsync("""
                public void M(AsyncLock<List<string>>? optionalLock)
                {
                    if (CheckCondition() && this.asyncLock.TryAcquire(out var handle))
                    {
                        using (handle)
                        {
                            handle.State.Add("a");
                        }
                    }

                    if (optionalLock is not null && optionalLock.TryAcquire(out var h2))
                    {
                        using (h2)
                        {
                            h2.State.Add("b");
                        }
                    }
                }
            """);
    }

    [TestMethod]
    public async Task TryAcquire_NegatedGuardWithEarlyExit_IsAllowed()
    {
        await VerifyAsync("""
                public void ReturnGuard()
                {
                    if (!this.asyncLock.TryAcquire(out var handle))
                    {
                        return;
                    }

                    using (handle)
                    {
                        handle.State.Add("a");
                    }
                }

                public void ThrowGuard()
                {
                    if (!this.asyncLock.TryAcquire(out var handle))
                    {
                        throw new InvalidOperationException();
                    }

                    using var _ = handle;
                    handle.State.Add("a");
                }

                public void ContinueGuard()
                {
                    for (int i = 0; i < 3; i++)
                    {
                        if (!this.asyncLock.TryAcquire(out var handle))
                        {
                            continue;
                        }

                        using (handle)
                        {
                            handle.State.Add("a");
                        }
                    }
                }

                public void NegatedWithLeftHandOr()
                {
                    if (!CheckCondition() || !this.asyncLock.TryAcquire(out var handle))
                    {
                        return;
                    }

                    using (handle)
                    {
                        handle.State.Add("a");
                    }
                }

                public void NegatedWithElse()
                {
                    if (!this.asyncLock.TryAcquire(out var handle))
                    {
                        DoWork();
                    }
                    else
                    {
                        using (handle)
                        {
                            handle.State.Add("a");
                        }
                    }
                }
            """);
    }

    [TestMethod]
    public async Task TryAcquire_InlineTernaryInsideUsing_IsAllowed()
    {
        await VerifyAsync("""
                public async Task InlineTernaryUsing(CancellationToken ct)
                {
                    using (this.asyncLock.TryAcquire(out var h1) ? h1 : null)
                    {
                        h1?.State.Add("a");
                    }

                    using var _ = this.asyncLock.TryAcquire(out var h2) ? h2 : null;

                    using var h3 = this.asyncLock.TryAcquire(out var fast) ? fast : await this.asyncLock.AcquireAsync(ct);
                    h3.State.Add("b");
                }
            """);
    }

    [TestMethod]
    public async Task TryAcquire_StandaloneFollowedByUsing_IsAllowed()
    {
        await VerifyAsync("""
                public void StandaloneUsing()
                {
                    var acquired = this.asyncLock.TryAcquire(out var h1);
                    using (h1)
                    {
                        if (acquired)
                        {
                            h1!.State.Add("a");
                        }
                    }

                    bool ok;
                    ok = this.asyncLock.TryAcquire(out var h2);
                    using (h2)
                    {
                        if (ok)
                        {
                            h2!.State.Add("b");
                        }
                    }
                }
            """);
    }

    [TestMethod]
    public async Task TryAcquire_SwitchCaseWithoutBraces_AndBclMaybeNullWhenFalse_AreAllowed()
    {
        await VerifyAsync("""
                public void SwitchCase(int mode, ConcurrentQueue<StateHandle<List<string>>> queue)
                {
                    switch (mode)
                    {
                        case 0:
                            if (!this.asyncLock.TryAcquire(out var h1))
                            {
                                break;
                            }

                            using (h1)
                            {
                                h1.State.Add("a");
                            }

                            break;
                        case 1:
                            if (queue.TryDequeue(out var h2))
                            {
                                using (h2)
                                {
                                    h2.State.Add("b");
                                }
                            }

                            break;
                    }
                }
            """);
    }

    [TestMethod]
    public async Task RWAsyncLockAndPriorityAsyncLock_TryAcquireVariants_AreAllowed()
    {
        await VerifyAsync("""
                public void M()
                {
                    if (this.rwLock.TryAcquireReader(out var reader))
                    {
                        using (reader)
                        {
                            _ = reader.State.Count;
                        }
                    }

                    if (this.rwLock.TryAcquireWriter(out var writer))
                    {
                        using (writer)
                        {
                            writer.State.Add("a");
                        }
                    }

                    if (this.priorityLock.TryAcquire(out var priority))
                    {
                        using (priority)
                        {
                            priority.State.Add("b");
                        }
                    }
                }
            """);
    }

    // =========================================================================
    // Allowed patterns: Direct ownership transfer
    // =========================================================================

    [TestMethod]
    public async Task OwnershipTransfer_DirectReturnAndOutForwarding_IsAllowed()
    {
        await VerifyAsync("""
                public ValueTask<StateHandle<List<string>>> ForwardValueTask(CancellationToken ct)
                    => this.asyncLock.AcquireAsync(ct);

                public Task<StateHandle<List<string>>> ForwardAsTask(CancellationToken ct)
                    => this.asyncLock.AcquireAsync(ct).AsTask();

                public async ValueTask<StateHandle<List<string>>> ForwardAwaited(CancellationToken ct)
                    => await this.asyncLock.AcquireAsync(ct);

                public ValueTask<StateHandle<List<string>>> FastPathFromResult(CancellationToken ct)
                {
                    if (this.asyncLock.TryAcquire(out var h))
                    {
                        return ValueTask.FromResult(h);
                    }

                    return this.asyncLock.AcquireAsync(ct);
                }

                public ValueTask<StateHandle<List<string>>> ReturnNewValueTaskFromTask(CancellationToken ct)
                    => new ValueTask<StateHandle<List<string>>>(this.asyncLock.AcquireAsync(ct).AsTask());

                public StateHandle<List<string>>? PositiveIfReturn()
                {
                    if (this.asyncLock.TryAcquire(out var h))
                    {
                        return h;
                    }

                    return null;
                }

                public StateHandle<List<string>>? NegatedGuardReturn()
                {
                    if (!this.asyncLock.TryAcquire(out var h))
                    {
                        return null;
                    }

                    return h;
                }

                public bool ForwardTryAcquire([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                    => this.asyncLock.TryAcquire(out handle);

                public bool PositiveIfAssignToOut([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    if (this.asyncLock.TryAcquire(out var local))
                    {
                        handle = local;
                        return true;
                    }

                    handle = null;
                    return false;
                }

                public bool ForwardMaybeNull([MaybeNullWhen(false)] out StateHandle<List<string>> handle)
                    => this.asyncLock.TryAcquire(out handle);
            """);
    }

    [TestMethod]
    public async Task OutTransfers_RequireBooleanSuccessRegardlessOfAnnotation()
    {
        await VerifyAsync("""
                public int NonBoolConstantReturn(out StateHandle<List<string>>? handle)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        handle = local;
                        return 1;
                    }

                    handle = null;
                    return 0;
                }

                public bool RuntimeResult(bool ok, out StateHandle<List<string>> handle)
                {
                    handle = {|SK01:this.AcquireSync()|};
                    return ok;
                }

                public bool ForwardUnknown(out StateHandle<List<string>>? handle)
                    => this.UnannotatedTryAcquire({|SK01:out handle|});
            """);
    }

    // =========================================================================
    // Disallowed patterns: Ignored, discarded, manual dispose, and try/finally
    // =========================================================================

    [TestMethod]
    public async Task UnawaitedOrDiscardedAcquire_ReportsDiagnostic()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    {|SK01:this.asyncLock.AcquireAsync(ct)|};
                    {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    _ = {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }
            """);
    }

    [TestMethod]
    public async Task ManualDisposeAndTryFinally_ReportDiagnostic()
    {
        await VerifyAsync("""
                public async Task ManualDispose(CancellationToken ct)
                {
                    var handle = {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    handle.State.Add("a");
                    handle.Dispose();
                }

                public async Task TryFinallyAdjacent(CancellationToken ct)
                {
                    var handle = {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    try
                    {
                        handle.State.Add("a");
                    }
                    finally
                    {
                        handle.Dispose();
                    }
                }

                public async Task TryFinallyPreDeclared(CancellationToken ct)
                {
                    StateHandle<List<string>>? handle = null;
                    try
                    {
                        handle = {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                        handle.State.Add("a");
                    }
                    finally
                    {
                        handle?.Dispose();
                    }
                }
            """);
    }

    [TestMethod]
    public async Task StoringTaskInLocalOrBlockingResultOrWaitAsyncOrWhenAny_ReportsDiagnostic()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    var task = {|SK01:this.asyncLock.AcquireAsync(ct)|};
                    using var h1 = await task;

                    using var h2 = {|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|}.Result;

                    using var h3 = await {|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|}.WaitAsync(TimeSpan.FromSeconds(1), ct);

                    await Task.WhenAny({|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|}, Task.Delay(10, ct));
                }
            """);
    }

    [TestMethod]
    public async Task PassingUnownedHandleToMethodOrStoringInField_ReportsDiagnostic()
    {
        await VerifyAsync("""
                public async Task M(CancellationToken ct)
                {
                    AcceptHandle({|SK01:await this.asyncLock.AcquireAsync(ct)|});
                    this.storedHandle = {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }
            """);
    }

    [TestMethod]
    public async Task SubsequentUsesOfDisposedOrBorrowedHandles_AreOutsideAcquisitionAnalysis()
    {
        await VerifyAsync("""
                public StateHandle<List<string>> M(StateHandle<List<string>> borrowed)
                {
                    this.storedHandle = borrowed;
                    using var h = this.AcquireSync();
                    return h;
                }
            """);
    }

    // =========================================================================
    // Disallowed patterns: Type erasure, throwing casts, factories, lambdas,
    // method groups, property getters, yield return, enclosing cleanup
    // =========================================================================

    [TestMethod]
    public async Task TypeErasingAndThrowingConversions_ReportDiagnostic()
    {
        await VerifyAsync("""
                public Task ReturnNonGenericTask(CancellationToken ct)
                    => {|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|};

                public object ReturnBoxedValueTask(CancellationToken ct)
                    => {|SK01:this.asyncLock.AcquireAsync(ct)|};

                public async Task AwaitCastToNonGenericTask(CancellationToken ct)
                {
                    await (Task){|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|};
                }

                public async Task AwaitWidenedConditionalTask(bool flag, CancellationToken ct)
                {
                    await (flag ? {|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|} : Task.CompletedTask);
                }

                public System.Runtime.CompilerServices.ConfiguredValueTaskAwaitable<StateHandle<List<string>>> ReturnConfiguredAwaitable(CancellationToken ct)
                    => {|SK01:this.asyncLock.AcquireAsync(ct)|}.ConfigureAwait(false);

                public async Task<IDisposable> ReturnAsIDisposable(CancellationToken ct)
                    => {|SK01:await this.asyncLock.AcquireAsync(ct)|};

                public async Task<object> ReturnAsObject(CancellationToken ct)
                    => {|SK01:await this.asyncLock.AcquireAsync(ct)|};

                public async Task UsingWithAsCastOrDowncast(CancellationToken ct)
                {
                    using var s = ((object){|SK01:await this.asyncLock.AcquireAsync(ct)|}) as Stream;
                    using var d = {|SK01:await this.asyncLock.AcquireAsync(ct)|} as IDisposable;
                    using var bad = (StateHandle<int>)(IDisposable){|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }

                public void ThrowingUserDefinedConversionAfterTryAcquire()
                {
                    ThrowingBoolWrapper w = this.asyncLock.TryAcquire({|SK01:out var h|});
                    using (h)
                    {
                        _ = w;
                    }
                }
            """);
    }

    [TestMethod]
    public async Task ConfigureAwait_UnsafeArgumentsAndOverloads_ReportDiagnostic()
    {
        await VerifyAsync("""
                public async Task M(bool continueOnCapturedContext, CancellationToken ct)
                {
                    using var variable = await {|SK01:this.asyncLock.AcquireAsync(ct)|}.ConfigureAwait(continueOnCapturedContext);
                    using var conditional = await (continueOnCapturedContext
                        ? {|SK01:this.asyncLock.AcquireAsync(ct)|}.ConfigureAwait(false)
                        : {|SK01:this.otherLock.AcquireAsync(ct)|}.ConfigureAwait(false));
                    using var badCall = await {|SK01:this.asyncLock.AcquireAsync(ct)|}.ConfigureAwait(CheckCondition());
                    using var badOptions = await {|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|}.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            """);
    }

    [TestMethod]
    public async Task TaskFactoriesAndNestedTaskReturn_HandledCorrectly()
    {
        await VerifyAsync("""
                public async Task<Task<StateHandle<List<string>>>> NestedTaskReturn_ReportsDiagnostic(CancellationToken ct)
                    => {|SK01:Task.FromResult(await this.asyncLock.AcquireAsync(ct))|};

                public async Task<Task<StateHandle<List<string>>>> PassingHandleAsTaskState_ReportsDiagnostic(CancellationToken ct)
                    => {|SK01:new Task<StateHandle<List<string>>>(_ => null!, {|SK01:await this.asyncLock.AcquireAsync(ct)|})|};

                public async Task DiscardedValueTaskFromResult_ReportsDiagnostic(CancellationToken ct)
                {
                    {|SK01:ValueTask.FromResult(await this.asyncLock.AcquireAsync(ct))|};
                }
            """);
    }

    [TestMethod]
    public async Task LambdasMethodGroupsAndPropertyGetters_ReportDiagnostic()
    {
        await VerifyAsync("""
                public ValueTask<StateHandle<List<string>>> GetterAcquisition => {|SK01:this.asyncLock.AcquireAsync(CancellationToken.None)|};

                private Task<StateHandle<List<string>>> AcquireHelper(AsyncLock<List<string>> l)
                    => l.AcquireAsync(CancellationToken.None).AsTask();

                public async Task M(AsyncLock<List<string>>[] locks, CancellationToken ct)
                {
                    _ = await Task.WhenAll(locks.Select(l => {|SK01:l.AcquireAsync(ct).AsTask()|}));
                    _ = await Task.WhenAll(locks.Select(async l => {|SK01:await l.AcquireAsync(ct)|}));
                    _ = await Task.WhenAll(locks.Select({|SK01:this.AcquireHelper|}));

                    Func<CancellationToken, ValueTask<StateHandle<List<string>>>> fn = {|SK01:this.asyncLock.AcquireAsync|};
                    _ = fn;

                    ValueTask<StateHandle<List<string>>> LocalAcquire() => this.asyncLock.AcquireAsync(ct);
                    using var h = await LocalAcquire();
                }
            """);
    }

    [TestMethod]
    public async Task LambdaReturns_ReportDelegateMessage()
    {
        await VerifyAsync("""
                public void M(CancellationToken ct)
                {
                    Func<StateHandle<List<string>>> sync = () => {|SK01:this.AcquireSync()|};
                    Func<ValueTask<StateHandle<List<string>>>> asyncFactory = () => {|SK01:this.asyncLock.AcquireAsync(ct)|};
                }
            """,
            expectedMessageSubstring: "Delegates cannot");
    }

    [TestMethod]
    public async Task StandaloneTryWithManualDisposal_DoesNotRecommendAnAnnotation()
    {
        await VerifyAsync("""
                public void M()
                {
                    this.UnannotatedTryAcquire({|SK01:out var h|});
                    h?.Dispose();
                }
            """,
            expectedMessageSubstring: "must be disposed with 'using'");
    }

    [TestMethod]
    public async Task YieldReturnAndYieldBreak_HandledCorrectly()
    {
        await VerifyAsync("""
                public async IAsyncEnumerable<StateHandle<List<string>>> YieldReturnHandle(CancellationToken ct)
                {
                    yield return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }

                public IEnumerable<int> YieldReturnDoesNotExitGuard()
                {
                    if (!this.asyncLock.TryAcquire({|SK01:out var h|}))
                    {
                        yield return 0;
                    }

                    using (h)
                    {
                        DoWork();
                    }
                }

                public IEnumerable<int> YieldBreakDoesExitGuard()
                {
                    if (!this.asyncLock.TryAcquire(out var h))
                    {
                        yield break;
                    }

                    using (h)
                    {
                        DoWork();
                    }

                    yield return 1;
                }
            """);
    }

    [TestMethod]
    public async Task ReturnInsideEnclosingFinallyOrUsing_ReportsDiagnostic()
    {
        await VerifyAsync("""
                public async Task<StateHandle<List<string>>> ThrowingFinally(CancellationToken ct)
                {
                    try
                    {
                        return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    }
                    finally
                    {
                        DoWork();
                    }
                }

                public async Task<StateHandle<List<string>>> EnclosingUsingStatement(CancellationToken ct)
                {
                    using (GetDisposable())
                    {
                        return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    }
                }

                public async Task<StateHandle<List<string>>> EnclosingUsingDeclaration(CancellationToken ct)
                {
                    using var d = GetDisposable();
                    return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }
            """);
    }

    [TestMethod]
    public async Task PropertyReference_UserPropertiesAndNameofAllowed_TaskResultChecked()
    {
        await VerifyAsync("""
                public void UserProperties(StateHandle<List<string>>[] handles, Task<StateHandle<List<string>>> task, Task<StateHandle<List<string>>>? maybeTask)
                {
                    this.HandleProp = null;
                    this.HandleProp?.Dispose();
                    _ = this.HandleProp?.State.Count;
                    _ = nameof(this.HandleProp);
                    _ = nameof(task.Result);
                    handles[0].Dispose();

                    using var ok1 = task.Result;
                    using var ok2 = maybeTask?.Result;
                    var leaked = {|SK01:task.Result|};
                    _ = leaked;
                }
            """);
    }

    // =========================================================================
    // Disallowed patterns: TryAcquire & out-parameter contract violations
    // =========================================================================

    [TestMethod]
    public async Task TryAcquire_UnsafePatterns_ReportDiagnostic()
    {
        await VerifyAsync("""
                public void UnsafeTryAcquire()
                {
                    _ = this.asyncLock.TryAcquire({|SK01:out _|});

                    if (this.asyncLock.TryAcquire({|SK01:out var h1|}))
                    {
                        h1.State.Add("a");
                        h1.Dispose();
                    }

                    if (this.asyncLock.TryAcquire({|SK01:out var h2|}))
                    {
                        DoWork();
                        using (h2)
                        {
                            h2.State.Add("a");
                        }
                    }

                    if (this.asyncLock.TryAcquire({|SK01:out var h3|}) && CheckCondition())
                    {
                        using (h3)
                        {
                            h3.State.Add("a");
                        }
                    }

                    if (!this.asyncLock.TryAcquire({|SK01:out var h4|}))
                    {
                        DoWork();
                    }

                    using (h4)
                    {
                        h4?.State.Add("a");
                    }

                    if (!this.asyncLock.TryAcquire({|SK01:out var h5|}) || CheckCondition())
                    {
                        return;
                    }

                    using (h5) { }
                }

                public void ThrowingEarlierDeclaratorInUsing()
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var h1|}))
                    {
                        using IDisposable first = GetDisposable(), second = h1;
                        _ = first;
                    }

                    if (this.asyncLock.TryAcquire({|SK01:out var h2|}))
                    {
                        using (IDisposable first = GetDisposable(), second = h2)
                        {
                            _ = first;
                        }
                    }
                }
            """);
    }

    [TestMethod]
    public async Task MultipleHandleOutputs_CannotShareOneUsingOrTransfer()
    {
        await VerifyAsync("""
                private StateHandle<List<string>> Both(out StateHandle<List<string>> other)
                    => throw new NotImplementedException();

                private bool Two([NotNullWhen(true)] out StateHandle<List<string>>? first,
                    [NotNullWhen(true)] out StateHandle<List<string>>? second)
                    => throw new NotImplementedException();

                public void Clobber()
                {
                    StateHandle<List<string>> h;
                    using var result = Both({|SK01:out h|});

                    if (Two({|SK01:out h|}, {|SK01:out h|}))
                        using (h) { }
                }

                public bool Forward(out StateHandle<List<string>>? h)
                    => Two({|SK01:out h|}, {|SK01:out h|});

                public bool ForwardWithAnotherOutput(out StateHandle<List<string>>? first, out StateHandle<List<string>>? second)
                {
                    first = null;
                    return this.asyncLock.TryAcquire({|SK01:out second|});
                }

                public StateHandle<List<string>> ReturnWithAnotherOutput(out StateHandle<List<string>>? other)
                {
                    other = null;
                    return {|SK01:this.AcquireSync()|};
                }
            """);
    }

    [TestMethod]
    public async Task Deconstruct_CannotTransferAnAcquisitionToAnImplicitOutArgument()
    {
        await VerifyAsync("""
                public void Deconstruct(out StateHandle<List<string>>? handle, out int n)
                {
                    n = 0;
                    if (this.asyncLock.TryAcquire({|SK01:out var h|}))
                    {
                        handle = h;
                        return;
                    }

                    handle = null;
                }

                public void Discard() { var (_, n) = this; }
            """);
    }

    [TestMethod]
    public async Task Constructor_CannotTransferThroughOut()
    {
        await VerifyAsync("""
                public TestClass(out StateHandle<List<string>> handle)
                {
                    handle = {|SK01:this.AcquireSync()|};
                    return;
                }
            """);
    }

    [TestMethod]
    public async Task OutParameterContractViolations_ReportDiagnostic()
    {
        await VerifyAsync("""
                public bool WorkAfterOutAssign([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        handle = local;
                        DoWork();
                        return true;
                    }

                    handle = null;
                    return false;
                }

                public bool ThrowingReturnAfterOutAssign([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        handle = local;
                        return CheckCondition();
                    }

                    handle = null;
                    return false;
                }

                public bool RuntimeBoolReturnWithNotNullWhenTrue(bool ready, [NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        handle = local;
                        return ready;
                    }

                    handle = null;
                    return false;
                }

                public bool UnrelatedBoolReturnAfterCapturedTryAcquire(bool otherFlag, [NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    var acquired = this.asyncLock.TryAcquire({|SK01:out handle|});
                    _ = acquired;
                    return otherFlag;
                }

                public bool ForwardingUnannotatedCalleeToAnnotatedOut([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                    => this.UnannotatedTryAcquire({|SK01:out handle|});

                public bool AssignToOutIDisposable(out IDisposable? d)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        d = local;
                        return true;
                    }

                    d = null;
                    return false;
                }
            """);
    }

    [TestMethod]
    public async Task UnannotatedTryMethod_RequiresUnconditionalDisposal()
    {
        await VerifyAsync("""
                public void BranchOnly_ReportsDiagnostic()
                {
                    if (this.UnannotatedTryAcquire({|SK01:out var h|}))
                    {
                        using (h)
                        {
                            h?.State.Add("a");
                        }
                    }
                }

                public void UnconditionalDisposal_IsAllowed()
                {
                    this.UnannotatedTryAcquire(out var h);
                    using (h)
                    {
                        h?.State.Add("a");
                    }
                }
            """);
    }

    [TestMethod]
    public async Task CovariantDelegates_ReportDiagnostic()
    {
        await VerifyAsync("""
                private Task<StateHandle<List<string>>> AcquireAsTask(CancellationToken ct)
                    => this.asyncLock.AcquireAsync(ct).AsTask();

                public async Task M(AsyncLock<List<string>>[] locks, CancellationToken ct)
                {
                    Func<CancellationToken, Task> f1 = {|SK01:this.AcquireAsTask|};
                    Func<IDisposable> f2 = {|SK01:this.AcquireSync|};
                    Func<object> f3 = {|SK01:this.AcquireSync|};
                    await Task.WhenAll(locks.Select<AsyncLock<List<string>>, Task>({|SK01:this.AcquireAsTaskForLock|}));
                    _ = (f1, f2, f3);
                }

                private Task<StateHandle<List<string>>> AcquireAsTaskForLock(AsyncLock<List<string>> l)
                    => l.AcquireAsync(CancellationToken.None).AsTask();
            """);
    }

    [TestMethod]
    public async Task DiscardedTryAcquireFollowedByReturnTrue_ReportsDiagnostic()
    {
        await VerifyAsync("""
                public bool DiscardedTry([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    this.asyncLock.TryAcquire({|SK01:out handle|});
                    return true;
                }

                public bool DiscardedOptionalTry(AsyncLock<List<string>>? opt, [NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    handle = null;
                    opt?.TryAcquire({|SK01:out handle|});
                    return true;
                }
            """);
    }

    [TestMethod]
    public async Task NameofChain_NullTaskFactory_AndArrayForeach_AreAllowed()
    {
        await VerifyAsync("""
                private static readonly Task<StateHandle<List<string>>?> CachedNullTask =
                    Task.FromResult<StateHandle<List<string>>?>(null);

                private static readonly ValueTask<StateHandle<List<string>>?> CachedNullValueTask =
                    new ValueTask<StateHandle<List<string>>?>((StateHandle<List<string>>?)null);

                public void NameofMemberChain(Task<StateHandle<List<string>>> task)
                {
                    _ = nameof(task.Result.State);
                    _ = CachedNullTask;
                    _ = CachedNullValueTask;
                }

                public async Task NullableValueTaskInTernaryAndSwitch(
                    bool useFirst,
                    int mode,
                    AsyncLock<List<string>>? opt1,
                    AsyncLock<List<string>>? opt2,
                    CancellationToken ct)
                {
                    using var h1 = await ((useFirst ? opt1?.AcquireAsync(ct) : opt2?.AcquireAsync(ct)) ?? this.asyncLock.AcquireAsync(ct));
                    using var h2 = await ((mode switch { 0 => opt1?.AcquireAsync(ct), _ => null }) ?? this.asyncLock.AcquireAsync(ct));
                    h1.State.Add("a");
                    h2.State.Add("b");
                }

                public StateHandle<List<string>>? ReturnInsideArrayForeach(AsyncLock<List<string>>[] locks)
                {
                    foreach (var l in locks)
                    {
                        if (l.TryAcquire(out var h))
                        {
                            return h;
                        }
                    }

                    return null;
                }
            """);
    }

    [TestMethod]
    public async Task PragmaSuppressionAndExplicitInterfaceImplementation_WorkAsExpected()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            #nullable enable
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.StateKeeper;

            public interface ILockProvider
            {
                ValueTask<StateHandle<List<string>>> AcquireAsync(CancellationToken ct);
                ValueTask<StateHandle<List<string>>> HandleProperty { get; }
            }

            public sealed class Provider : ILockProvider
            {
                private readonly AsyncLock<List<string>> asyncLock = new(new List<string>());
                private StateHandle<List<string>>? stored;

                ValueTask<StateHandle<List<string>>> ILockProvider.AcquireAsync(CancellationToken ct)
                    => this.asyncLock.AcquireAsync(ct);

                ValueTask<StateHandle<List<string>>> ILockProvider.HandleProperty
                    => {|SK01:this.asyncLock.AcquireAsync(CancellationToken.None)|};

                public async Task SuppressedManualStorage(CancellationToken ct)
                {
            #pragma warning disable SK01
                    this.stored = await this.asyncLock.AcquireAsync(ct);
            #pragma warning restore SK01
                    this.stored.Dispose();
                }
            }
            """);
    }

    [TestMethod]
    public async Task ConditionalDisposal_UsesOnlyTheCalledSignaturesAnnotation()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            using System.Diagnostics.CodeAnalysis;
            using Microsoft.StateKeeper;

            interface IProvider
            {
                bool TryGet([NotNullWhen(true)] out StateHandle<string>? handle);
            }

            class Provider : IProvider
            {
                private readonly AsyncLock<string> asyncLock = new("");

                public bool TryGet(out StateHandle<string>? handle) => this.asyncLock.TryAcquire(out handle);

                static void Use(Provider provider, IProvider contract)
                {
                    if (provider.TryGet({|SK01:out var h|}))
                        using (h) { }

                    if (contract.TryGet(out var other))
                        using (other) { }
                }
            }
            """,
            expectedMessageSubstring: "[NotNullWhen(true)]");
    }

    [TestMethod]
    public async Task OutForwarding_WithFallbackOrLoopBreak_ReportsDiagnostic()
    {
        await VerifyAsync("""
                public bool OrWithFallbackFlag(bool fallback, [NotNullWhen(true)] out StateHandle<List<string>>? handle)
                    => this.asyncLock.TryAcquire({|SK01:out handle|}) || fallback;

                public bool LoopBreakInOutForwarding([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    while (true)
                    {
                        if (!this.asyncLock.TryAcquire({|SK01:out handle|}))
                        {
                            break;
                        }

                        return true;
                    }

                    return true;
                }
            """);
    }

    [TestMethod]
    public async Task ReturnInsideForeachOrUsing_ReportsCleanupMessage()
    {
        await VerifyAsync("""
                public StateHandle<List<string>>? ReturnInsideListForeach(List<AsyncLock<List<string>>> locks)
                {
                    foreach (var l in locks)
                    {
                        if (l.TryAcquire({|SK01:out var h|}))
                        {
                            return h;
                        }
                    }

                    return null;
                }

                public async Task<StateHandle<List<string>>> ReturnInsideUsingMessageCheck(CancellationToken ct)
                {
                    using var d = GetDisposable();
                    return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }

                public async Task<StateHandle<List<string>>> ReturnInsideAwaitUsingMessageCheck(CancellationToken ct)
                {
                    await using var ms = new MemoryStream();
                    return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }
            """,
            expectedMessageSubstring: "enclosing 'using', 'finally', or 'foreach'");
    }

    [TestMethod]
    public async Task UnannotatedTryInCondition_ReportsMissingContract()
    {
        await VerifyAsync("""
                public void UnannotatedMessageCheck()
                {
                    if (this.UnannotatedTryAcquire({|SK01:out var h|}))
                    {
                        using (h) { }
                    }
                }
            """,
            expectedMessageSubstring: "[NotNullWhen(true)]");
    }

    [TestMethod]
    public async Task DiscardedConditionalAsTask_ReportsOneTaskDiagnostic()
    {
        await VerifyAsync("""
                public void DiscardedWrappedAsTask(bool flag, CancellationToken ct)
                {
                    {|SK01:(flag ? this.asyncLock.AcquireAsync(ct) : this.otherLock.AcquireAsync(ct)).AsTask()|};
                }
            """,
            expectedMessageSubstring: "directly awaited");
    }

    [TestMethod]
    public async Task ImmediateTransfersAndNonAcquiringExpressions_AreAllowed()
    {
        await VerifyAsync("""
                private const StateHandle<List<string>>? ConstNullHandle = null;

                public async Task SafeAdditions(bool canFastPath, CancellationToken ct)
                {
                    _ = new ValueTask<StateHandle<List<string>>?>();
                    _ = Task.FromResult(ConstNullHandle);

                    using var h = canFastPath && this.asyncLock.TryAcquire(out var fast)
                        ? fast
                        : await this.asyncLock.AcquireAsync(ct);
                    h.State.Add("a");
                }

                public StateHandle<List<string>>? StandaloneTryAcquireThenReturn()
                {
                    this.asyncLock.TryAcquire(out var h);
                    return h;
                }

                public StateHandle<List<string>>? ReturnInsideReadOnlySpanForeach(ReadOnlySpan<AsyncLock<List<string>>> locks)
                {
                    foreach (var l in locks)
                    {
                        if (l.TryAcquire(out var h))
                        {
                            return h;
                        }
                    }

                    return null;
                }

                public IDisposable UnrelatedUsingIDisposableIsNotFlagged()
                {
                    using IDisposable ms = new MemoryStream();
                    return ms;
                }
            """);
    }

    [TestMethod]
    public async Task RawLockHandles_SafePatternsAreAllowed()
    {
        await VerifyAsync("""
                private readonly Microsoft.StateKeeper.Raw.RawAsyncLock rawLock = new();
                private readonly Microsoft.StateKeeper.Raw.RawRWAsyncLock rawRWLock = new();
                private readonly Microsoft.StateKeeper.Raw.RawPriorityAsyncLock<int> rawPriorityLock = new();

                public async Task Using(CancellationToken ct)
                {
                    using (await this.rawLock.AcquireAsync(ct))
                    {
                        DoWork();
                    }

                    using var writer = await this.rawRWLock.AcquireWriteLockAsync(ct).ConfigureAwait(false);
                    using IDisposable priority = await this.rawPriorityLock.AcquireAsync(1, ct);
                }

                public void TryUsing()
                {
                    if (this.rawRWLock.TryAcquireReadLock(out var reader))
                    {
                        using (reader)
                        {
                            DoWork();
                        }
                    }

                    if (!this.rawLock.TryAcquire(out var handle))
                    {
                        return;
                    }

                    using var _ = handle;
                }

                public ValueTask<Microsoft.StateKeeper.Raw.LockHandle> TransferTask(CancellationToken ct) => this.rawLock.AcquireAsync(ct);

                public bool TransferOut([NotNullWhen(true)] out Microsoft.StateKeeper.Raw.LockHandle? handle) => this.rawLock.TryAcquire(out handle);
            """);
    }

    [TestMethod]
    public async Task RawLockHandles_UnsafePatternsReportDiagnostics()
    {
        await VerifyAsync("""
                private readonly Microsoft.StateKeeper.Raw.RawAsyncLock rawLock = new();

                public async Task ManualDispose(CancellationToken ct)
                {
                    var handle = {|SK01:await this.rawLock.AcquireAsync(ct)|};
                    DoWork();
                    handle.Dispose();
                }

                public void ManualTryDispose()
                {
                    if (this.rawLock.TryAcquire({|SK01:out var handle|}))
                    {
                        DoWork();
                        handle.Dispose();
                    }
                }

                public void DiscardedTask(CancellationToken ct)
                {
                    _ = {|SK01:this.rawLock.AcquireAsync(ct)|};
                }

                public async Task<IDisposable> TypeErasingReturn(CancellationToken ct)
                {
                    return {|SK01:await this.rawLock.AcquireAsync(ct)|};
                }

                public StateHandle<List<string>>? BothHandleTypes(out Microsoft.StateKeeper.Raw.LockHandle? raw)
                {
                    this.rawLock.TryAcquire({|SK01:out raw|});
                    return {|SK01:this.AcquireSync()|};
                }
            """);
    }
    [TestMethod]
    public async Task CovariantOverrideErasingHandle_ReportsDiagnostic()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            #nullable enable
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.StateKeeper;

            public class BaseRunner
            {
                public virtual Task RunAsync(CancellationToken ct) => Task.CompletedTask;
            }

            public sealed class DerivedRunner : BaseRunner
            {
                private readonly AsyncLock<List<string>> asyncLock = new(new List<string>());

                public override Task<StateHandle<List<string>>> RunAsync(CancellationToken ct)
                    => {|SK01:this.asyncLock.AcquireAsync(ct).AsTask()|};
            }
            """);
    }

    [TestMethod]
    public async Task TimeoutHelpersAndSafeTaskAdapters_AreAllowed()
    {
        await VerifyAsync("""
                private static readonly Task<StateHandle<List<string>>> DisposedTask =
                    Task.FromException<StateHandle<List<string>>>(new ObjectDisposedException("lock"));

                private static readonly Task<StateHandle<List<string>>> CanceledTask =
                    Task.FromCanceled<StateHandle<List<string>>>(new CancellationToken(canceled: true));

                public async ValueTask<StateHandle<List<string>>> AcquireWithTimeoutAsync(TimeSpan timeout, CancellationToken ct)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(timeout);
                    return await this.asyncLock.AcquireAsync(cts.Token);
                }

                public StateHandle<List<string>>? ReturnInsideImmutableArrayForeach(ImmutableArray<AsyncLock<List<string>>> locks)
                {
                    foreach (var l in locks)
                    {
                        if (l.TryAcquire(out var h))
                        {
                            return h;
                        }
                    }

                    return null;
                }

                public ValueTask<StateHandle<List<string>>?> StandaloneTryAcquireFromResult()
                {
                    this.asyncLock.TryAcquire(out var h);
                    return ValueTask.FromResult(h);
                }

                public async Task SafeConfigureAwaitOptions(CancellationToken ct)
                {
                    _ = (DisposedTask, CanceledTask);
                    using var h1 = await this.asyncLock.AcquireAsync(ct).AsTask().ConfigureAwait(ConfigureAwaitOptions.None);
                    using var h2 = await this.otherLock.AcquireAsync(ct).AsTask().ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.ForceYielding);
                    h1.State.Add("a");
                    h2.State.Add("b");
                }
            """);
    }

    [TestMethod]
    public async Task OrdinaryAcquisitions_RejectIntermediateLocals()
    {
        await VerifyAsync("""
                public async Task DisposeLater(CancellationToken ct)
                {
                    var h = {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    using (h) { }

                    StateHandle<List<string>> other;
                    other = {|SK01:await this.otherLock.AcquireAsync(ct)|};
                    using (other) { }

                    using (other = {|SK01:await this.otherLock.AcquireAsync(ct)|}) { }
                }

                public StateHandle<List<string>> ReturnLocal()
                {
                    var h = {|SK01:this.AcquireSync()|};
                    return h;
                }
            """);
    }

    [TestMethod]
    public async Task HandOverHandLockingAndDirectTransfer_AreAllowed()
    {
        await VerifyAsync("""
                private ref StateHandle<List<string>>? GetFieldRef() => ref this.storedHandle;

                private static readonly ValueTask<StateHandle<List<string>>> VtDisposed =
                    ValueTask.FromException<StateHandle<List<string>>>(new ObjectDisposedException("lock"));

                private static readonly ValueTask<StateHandle<List<string>>> VtCanceled =
                    ValueTask.FromCanceled<StateHandle<List<string>>>(new CancellationToken(canceled: true));

                public async ValueTask<StateHandle<List<string>>> HandOverHandAcquireAsync(CancellationToken ct)
                {
                    using var outer = await this.asyncLock.AcquireAsync(ct);
                    return await this.otherLock.AcquireAsync(ct);
                }

                public void RefReturningAccessorBinding()
                {
                    this.GetFieldRef()?.Dispose();
                    ref var slot = ref this.GetFieldRef();
                    _ = slot;
                }

                public bool TransferToOut([NotNullWhen(true)] out StateHandle<List<string>>? handle)
                {
                    handle = this.AcquireSync();
                    return true;
                }
            """);
    }

    [TestMethod]
    public async Task ReturningFromEnumerableForeach_ReportsCleanupMessage()
    {
        await VerifyAsync("""
                public StateHandle<List<string>>? ReturnInsideNonGenericForeach(System.Collections.IEnumerable locks)
                {
                    foreach (object item in locks)
                    {
                        if (item is AsyncLock<List<string>> l && l.TryAcquire({|SK01:out var h|}))
                        {
                            return h;
                        }
                    }

                    return null;
                }

                public StateHandle<List<string>>? ReturnInsideExplicitIEnumerableCastForeach(AsyncLock<List<string>>[] locks)
                {
                    foreach (var l in (IEnumerable<AsyncLock<List<string>>>)locks)
                    {
                        if (l.TryAcquire({|SK01:out var h|}))
                        {
                            return h;
                        }
                    }

                    return null;
                }
            """,
            expectedMessageSubstring: "enclosing 'using', 'finally', or 'foreach'");
    }

    [TestMethod]
    public async Task DuplicateTransferAndOutMethodGroup_ReportDiagnostic()
    {
        await VerifyAsync("""
                private delegate bool TryAcquireDelegate([NotNullWhen(true)] out StateHandle<List<string>>? handle);

                public StateHandle<List<string>>? DuplicateOwnershipViaOutAndReturn(out StateHandle<List<string>>? extraOut)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        extraOut = local;
                        return local;
                    }

                    extraOut = null;
                    return null;
                }

                public void OutMethodGroupDelegate()
                {
                    TryAcquireDelegate d = {|SK01:this.asyncLock.TryAcquire|};
                    _ = d;
                }
            """);
    }

    [TestMethod]
    public async Task TransferAcrossCleanup_RequiresKnownSafeResources()
    {
        await VerifyAsync("""
                private sealed class ThrowingCts : CancellationTokenSource
                {
                    protected override void Dispose(bool disposing) => throw new InvalidOperationException();
                }

                public StateHandle<List<string>> DerivedCts()
                {
                    using CancellationTokenSource cts = new ThrowingCts();
                    return {|SK01:this.AcquireSync()|};
                }

                public StateHandle<List<string>> CustomTimer(TimeProvider provider)
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1), provider);
                    return {|SK01:this.AcquireSync()|};
                }

                public StateHandle<List<string>> UnknownCts(CancellationTokenSource cts)
                {
                    using (cts)
                        return {|SK01:this.AcquireSync()|};
                }

                public StateHandle<List<string>> ConditionalResource(bool flag, CancellationToken ct)
                {
                    using var cts = flag ? new CancellationTokenSource() : CancellationTokenSource.CreateLinkedTokenSource(ct);
                    return {|SK01:this.AcquireSync()|};
                }

                public bool Forward(out StateHandle<List<string>>? handle)
                {
                    using var d = GetDisposable();
                    return this.asyncLock.TryAcquire({|SK01:out handle|});
                }

                public StateHandle<List<string>> LabeledCleanup()
                {
                    start: using var d = GetDisposable();
                    return {|SK01:this.AcquireSync()|};
                }

                public async ValueTask<StateHandle<List<string>>> MixedBranchUsingDeclaration(bool useLock, CancellationToken ct)
                {
                    using IDisposable outer = useLock
                        ? await this.asyncLock.AcquireAsync(ct)
                        : GetDisposable();
                    return {|SK01:await this.otherLock.AcquireAsync(ct)|};
                }

                public async ValueTask<StateHandle<List<string>>> MixedBranchUsingStatement(bool useLock, CancellationToken ct)
                {
                    using (useLock ? (IDisposable)await this.asyncLock.AcquireAsync(ct) : GetDisposable())
                    {
                        return {|SK01:await this.otherLock.AcquireAsync(ct)|};
                    }
                }

                public async ValueTask<StateHandle<List<string>>> ReturnInCatchWithFinally(CancellationToken ct)
                {
                    try
                    {
                        DoWork();
                        return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                    }
                    catch (InvalidOperationException)
                    {
                        return {|SK01:await this.otherLock.AcquireAsync(ct)|};
                    }
                    finally
                    {
                        DoWork();
                    }
                }
            """,
            expectedMessageSubstring: "enclosing 'using', 'finally', or 'foreach'");

        await VerifyAsync("""
                public async ValueTask<StateHandle<List<string>>> DirectUsingCts(TimeSpan timeout, CancellationToken ct)
                {
                    using (var cts = new CancellationTokenSource(timeout))
                    {
                        return await this.asyncLock.AcquireAsync(cts.Token);
                    }
                }

                public async ValueTask<StateHandle<List<string>>?> TryCatchWithoutFinally(TimeSpan timeout, CancellationToken ct)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(timeout);
                    try
                    {
                        return await this.asyncLock.AcquireAsync(cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return null;
                    }
                }
            """);
    }

    [TestMethod]
    public async Task ExpressionTreeAcquisitions_AreIgnored()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Linq.Expressions;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.StateKeeper;

            public interface IProvider
            {
                ValueTask<StateHandle<List<string>>> AcquireAsync(CancellationToken ct);
                StateHandle<List<string>> AcquireSync();
                bool TryAcquire(out StateHandle<List<string>>? handle);
            }

            public static class MockHarness
            {
                private static void Setup<TResult>(Expression<Func<IProvider, TResult>> expr) { _ = expr; }

                public static void Test(CancellationToken ct, StateHandle<List<string>> fakeHandle)
                {
                    Setup(p => p.AcquireAsync(ct));
                    Setup(p => p.AcquireSync());
                    StateHandle<List<string>>? result;
                    Setup(p => p.TryAcquire(out result));
                    Setup(p => ValueTask.FromResult(fakeHandle));
                    Expression<Func<StateHandle<List<string>>, StateHandle<List<string>>>> identity = h => h;
                }
            }
            """);
    }

    [TestMethod]
    public async Task UnawaitedTransfersAndDefaultDisposableStructs_RequireCleanupChecks()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Microsoft.StateKeeper;

            public struct DisposableStruct : IDisposable
            {
                public void Dispose() => throw new InvalidOperationException();
            }

            public sealed class ElisionAndDefaultStruct
            {
                private readonly AsyncLock<List<string>> asyncLock = new(new List<string>());
                private readonly AsyncLock<List<string>> otherLock = new(new List<string>());

                public ValueTask<StateHandle<List<string>>> ElidedTimeoutBug(TimeSpan timeout, CancellationToken ct)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(timeout);
                    return {|SK01:this.asyncLock.AcquireAsync(cts.Token)|};
                }

                public ValueTask<StateHandle<List<string>>> ElidedHandOverHandBug(CancellationToken ct)
                {
                    if (this.asyncLock.TryAcquire(out var outer))
                    {
                        using (outer)
                        {
                            return {|SK01:this.otherLock.AcquireAsync(ct)|};
                        }
                    }

                    return this.otherLock.AcquireAsync(ct);
                }

                public async ValueTask<StateHandle<List<string>>> DefaultDisposableStructUsing(CancellationToken ct)
                {
                    using var scope = default(DisposableStruct);
                    return {|SK01:await this.asyncLock.AcquireAsync(ct)|};
                }
            }
            """,
            expectedMessageSubstring: "enclosing 'using', 'finally', or 'foreach'");
    }

    [TestMethod]
    public async Task UnsafeConfigureAwaitAndTaskStorage_ReportDiagnostic()
    {
        await VerifyAsync("""
                private static bool StaticCaptureContext;
                private readonly bool captureContext;
                private Task? storedTask;

                public async Task StaticFieldConfigureAwait(CancellationToken ct)
                {
                    using var h = await {|SK01:this.asyncLock.AcquireAsync(ct)|}.ConfigureAwait(StaticCaptureContext);
                    using var other = await {|SK01:this.otherLock.AcquireAsync(ct)|}.ConfigureAwait(this.captureContext);
                    h.State.Add("a");
                }

                public async Task StoringHandleTaskAsNonGenericTask(CancellationToken ct)
                {
                    using var h = await this.asyncLock.AcquireAsync(ct);
                    this.storedTask = {|SK01:Task.FromResult(h)|};
                }
            """);
    }

    [TestMethod]
    public async Task WidenedTaskInitializer_ReportsOnlyTheFactory()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            using System.Threading.Tasks;
            using Microsoft.StateKeeper;

            public class Holder(StateHandle<string> handle)
            {
                public Task Stored { get; } = {|SK01:Task.FromResult(handle)|};
            }
            """);
    }

    [TestMethod]
    public async Task TryWrappers_CannotTransferHandleOnFalse()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            using System.Diagnostics.CodeAnalysis;
            using Microsoft.StateKeeper;

            public interface IProvider
            {
                bool TryGet([NotNullWhen(true)] out StateHandle<string>? handle);
            }

            public partial class Provider : IProvider
            {
                private readonly AsyncLock<string> asyncLock = new("");

                public partial bool TryGet(out StateHandle<string>? handle);
                public partial bool TryGet(out StateHandle<string>? handle)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        handle = local;
                        return false;
                    }

                    handle = null;
                    return false;
                }

                public bool TryOther([MaybeNullWhen(false)] out StateHandle<string> handle)
                {
                    if (this.asyncLock.TryAcquire({|SK01:out var local|}))
                    {
                        handle = local;
                        return false;
                    }

                    handle = null;
                    return false;
                }
            }
            """);
    }

    [TestMethod]
    public async Task CompilationWithoutStateKeeperReference_IsNoOp()
    {
        await AnalyzerTestHarness.VerifyAsync<HandleDisposalAnalyzer>(
            """
            #nullable enable
            using System.Threading.Tasks;

            public class PlainClass
            {
                public Task<int> M() => Task.FromResult(42);
            }
            """,
            includeStateKeeperReference: false);
    }
}
