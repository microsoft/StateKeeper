// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Microsoft.StateKeeper.Analyzers;

/// <summary>
/// Checks that each acquisition of a <c>StateHandle</c> leads directly to
/// a <c>using</c> or an ownership transfer. Subsequent uses of the handle are not tracked.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class StateHandleDisposalAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// The diagnostic ID reported when an acquired handle is not safely disposed or transferred.
    /// </summary>
    public const string DiagnosticId = "SK01";

    internal const string DefaultHandleMessage =
        "StateHandle must be disposed with 'using' or directly transferred to the caller";

    internal const string TaskOfHandleMessage =
        "Task producing a StateHandle must be directly awaited or returned to the caller";

    internal const string DelegateMessage =
        "Delegates cannot return or expose a StateHandle";

    internal const string MultipleOutputsMessage =
        "Transfer only one StateHandle per method call, through either the return value or one 'out' parameter";

    internal const string EnclosingCleanupTransferMessage =
        "Do not transfer a StateHandle across an enclosing 'using', 'finally', or 'foreach' block";

    internal const string UnannotatedTryMessage =
        "Dispose 'out' StateHandle unconditionally with 'using', or annotate the 'out' parameter with [NotNullWhen(true)]";

    private static readonly DiagnosticDescriptor Rule = new(
        id: DiagnosticId,
        title: "StateHandle must be safely disposed or transferred",
        messageFormat: "{0}",
        category: "Reliability",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        helpLinkUri: "https://github.com/microsoft/StateKeeper/blob/main/readme.md#safe-disposal-analyzer",
        description: "Failing to dispose an acquired StateHandle leaves the underlying lock held permanently. Always wrap acquired handles in a 'using' statement/declaration, or transfer ownership directly via 'return' or an 'out' parameter without disposing the handle before returning it.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            throw new ArgumentNullException(nameof(context));
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationContext =>
        {
            var symbols = KnownSymbols.Create(compilationContext.Compilation);
            if (symbols is null)
            {
                // Compilation does not reference Microsoft.StateKeeper; nothing to analyze.
                return;
            }

            // 1: Expressions producing StateHandle<T> or Task/ValueTask<StateHandle<T>>.
            compilationContext.RegisterOperationAction(
                opContext => AnalyzeValueProducingOperation(opContext, symbols),
                OperationKind.Await,
                OperationKind.Invocation,
                OperationKind.ObjectCreation,
                OperationKind.PropertyReference);

            // 2: 'out StateHandle<T>?' arguments (e.g. TryAcquire).
            compilationContext.RegisterOperationAction(
                opContext => AnalyzeOutArgument(opContext, symbols),
                OperationKind.Argument);

            // 3: Method groups converted to delegates.
            compilationContext.RegisterOperationAction(
                opContext => AnalyzeMethodGroup(opContext, symbols),
                OperationKind.DelegateCreation);
        });
    }

    // -------------------------------------------------------------------------
    // Entry point 1: Handle-producing and Task-of-handle-producing operations
    // -------------------------------------------------------------------------

    private static void AnalyzeValueProducingOperation(OperationAnalysisContext context, KnownSymbols symbols)
    {
        var operation = context.Operation;

        // Cheap type filter first so unrelated operations do zero tree walking.
        var isTaskOfHandle = symbols.IsTaskOfStateHandle(operation.Type);
        var isHandle = !isTaskOfHandle && symbols.IsStateHandle(operation.Type);
        if (!isTaskOfHandle && !isHandle)
        {
            return;
        }

        // nameof(...) and Expression<...> trees are never executed directly as runtime acquisitions.
        if (IsUnevaluated(operation, symbols))
        {
            return;
        }

        // Skip ref / ref readonly accessors (they alias existing storage rather than acquiring a new handle).
        if (isHandle
            && operation is IInvocationOperation { TargetMethod: { ReturnsByRef: true } or { ReturnsByRefReadonly: true } })
        {
            return;
        }

        // Only treat Task/ValueTask.Result as an acquisition. Other properties
        // of type StateHandle<T> may simply expose an existing handle.
        if (operation is IPropertyReferenceOperation propRef && !symbols.IsTaskOfStateHandleResultProperty(propRef))
        {
            return;
        }

        if (isTaskOfHandle)
        {
            if (IsNullTaskOfStateHandleFactory(operation, symbols))
            {
                return;
            }

            if (!IsTaskOfHandleSafelyConsumed(operation, context.ContainingSymbol, symbols, out var failureMessage))
            {
                context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), failureMessage));
            }
        }
        else
        {
            AnalyzeHandle(context, operation, symbols);
        }
    }

    /// <summary>
    /// A task that produces a handle must be awaited or returned directly to the caller.
    /// If wrapped by <c>AsTask()</c> or a <c>ValueTask</c> constructor, the outer task is checked separately.
    /// A final <c>ConfigureAwait</c> before <c>await</c> must use a safe constant argument.
    /// </summary>
    private static bool IsTaskOfHandleSafelyConsumed(
        IOperation operation,
        ISymbol containingSymbol,
        KnownSymbols symbols,
        out string failureMessage)
    {
        var current = operation;
        while (TryStepUpValueWrapper(
            current,
            symbols.IsTaskOrNullableTaskOfStateHandle,
            conv => IsSafeImplicitConversion(conv) && symbols.IsTaskOrNullableTaskOfStateHandle(conv.Type),
            out var next))
        {
            current = next;
        }

        // If present, ConfigureAwait must be the final step before await.
        var awaitable = current;
        if (current.Parent is IInvocationOperation configure && configure.Instance == current
            && IsSafeConfigureAwait(configure, symbols))
        {
            awaitable = configure;
        }

        if (awaitable.Parent is IAwaitOperation awaitOp && symbols.IsStateHandle(awaitOp.Type))
        {
            failureMessage = string.Empty;
            return true;
        }

        if ((current.Parent is IInvocationOperation inv && inv.Instance == current && symbols.IsValueTaskAsTaskInvocation(inv))
            || (current.Parent is IArgumentOperation arg && symbols.IsValueTaskFromTaskConstructor(arg)))
        {
            failureMessage = string.Empty;
            return true;
        }

        if (symbols.IsTaskOfStateHandle(current.Type) && current.Parent is IReturnOperation returnOp)
        {
            // Even non-throwing disposal can happen too early if acquisition is still pending.
            // For example, disposing a CancellationTokenSource disables its timeout.
            // Only allow these 'using' exemptions when wrapping an already-acquired handle.
            var isCompletedFactory = TryGetHandleFactoryArgument(current, symbols, out _);
            if (IsSafeOwnershipTransferReturn(returnOp, containingSymbol, symbols, out var returnFailure, allowNonThrowingUsingResources: isCompletedFactory))
            {
                failureMessage = string.Empty;
                return true;
            }

            failureMessage = returnFailure ?? TaskOfHandleMessage;
            return false;
        }

        failureMessage = TaskOfHandleMessage;
        return false;
    }

    /// <summary>
    /// An acquired handle must be directly owned by a <c>using</c>, directly returned,
    /// wrapped in <c>Task.FromResult</c>/<c>ValueTask.FromResult</c>/<c>new ValueTask</c>, or assigned
    /// to an <c>out</c> parameter immediately followed by <c>return true;</c>.
    /// </summary>
    private static void AnalyzeHandle(OperationAnalysisContext context, IOperation operation, KnownSymbols symbols)
    {
        // 1. Direct 'using' allows a non-throwing upcast to IDisposable.
        if (IsUsingResource(UnwrapTransparentHandleAncestors(operation, symbols, allowIDisposable: true)))
        {
            return;
        }

        // Remaining patterns require preserving StateHandle<T> (no type erasure to IDisposable/object).
        var current = UnwrapTransparentHandleAncestors(operation, symbols, allowIDisposable: false);
        var parent = current.Parent;

        // 2. Direct 'return <expr>;' or expression-bodied '=> <expr>;'
        string? failureMessage = null;
        if (parent is IReturnOperation returnOp
            && IsSafeOwnershipTransferReturn(returnOp, context.ContainingSymbol, symbols, out failureMessage))
        {
            return;
        }

        // 3. Wrapped directly in Task.FromResult / ValueTask.FromResult / new ValueTask<StateHandle<T>>(handle).
        if (parent is IArgumentOperation arg && symbols.IsTaskOfStateHandleFromHandleFactory(arg))
        {
            return;
        }

        // 4. Assigning to an 'out' parameter right before returning true.
        if (parent is ISimpleAssignmentOperation assignment
            && assignment.Value == current
            && assignment.Parent is IExpressionStatementOperation exprStmt
            && assignment.Target is IParameterReferenceOperation { Parameter.RefKind: RefKind.Out } paramRef
            && symbols.IsStateHandle(paramRef.Parameter.Type)
            && IsSafeOutParameterReturn(GetNextStatement(exprStmt), paramRef.Parameter, symbols, out failureMessage))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), failureMessage ?? DefaultHandleMessage));
    }

    private static bool IsUsingResource(IOperation unwrapped)
    {
        if (unwrapped.Parent is IUsingOperation usingOp && usingOp.Resources == unwrapped)
        {
            return true;
        }

        return TryGetEnclosingVariableDeclaration(unwrapped.Parent, out _, out var group)
            && group.Parent is IUsingOperation or IUsingDeclarationOperation;
    }

    // -------------------------------------------------------------------------
    // Entry point 2: 'out StateHandle<T>?' arguments (e.g. TryAcquire)
    // -------------------------------------------------------------------------

    private static void AnalyzeOutArgument(OperationAnalysisContext context, KnownSymbols symbols)
    {
        var argument = (IArgumentOperation)context.Operation;
        if (argument.Parameter?.RefKind != RefKind.Out
            || !symbols.IsStateHandle(argument.Parameter.Type)
            || IsUnevaluated(argument, symbols))
        {
            return;
        }

        var (isSafe, message) = EvaluateOutArgument(argument, context.ContainingSymbol, symbols);
        if (!isSafe)
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, argument.Syntax.GetLocation(), message));
        }
    }

    private static (bool IsSafe, string Message) EvaluateOutArgument(
        IArgumentOperation argument,
        ISymbol containingSymbol,
        KnownSymbols symbols)
    {
        var target = UnwrapOutTarget(argument.Value);
        if (target is IDiscardOperation || argument.Parent is not IInvocationOperation invocation)
        {
            return (false, DefaultHandleMessage);
        }

        // Two outputs can overwrite the same local before a single following 'using' runs.
        if (CountHandleOutputs(invocation.TargetMethod, symbols) > 1)
        {
            return (false, MultipleOutputsMessage);
        }

        var returnsBool = invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean;
        var hasTryContract = returnsBool && KnownSymbols.HasTryContractAttribute(argument.Parameter!);

        // Direct forwarding to the enclosing method's own 'out StateHandle<T>' parameter: 'return lock.TryAcquire(out handle);'
        if (target is IParameterReferenceOperation { Parameter.RefKind: RefKind.Out } paramRef
            && symbols.IsStateHandle(paramRef.Parameter.Type))
        {
            if (GetOutTransferError(paramRef.Parameter, symbols) is { } error)
            {
                return (false, error);
            }

            var unwrapped = UnwrapSafeParenthesesAndImplicitConversions(invocation);
            if (hasTryContract && unwrapped.Parent is IReturnOperation returnOp)
            {
                if (IsCleanReturn(returnOp, symbols, out var cleanFailure))
                {
                    return (true, string.Empty);
                }

                return (false, cleanFailure ?? DefaultHandleMessage);
            }

            return (false, DefaultHandleMessage);
        }

        // Acquiring into a local variable ('out var h' or 'out h').
        if (target is ILocalReferenceOperation { Local.IsRef: false } localRef)
        {
            if (IsTryAcquireLocalSafelyDisposed(invocation, localRef.Local, hasTryContract, containingSymbol, symbols, out var failureMessage))
            {
                return (true, string.Empty);
            }

            return (false, failureMessage ?? DefaultHandleMessage);
        }

        return (false, DefaultHandleMessage);
    }

    /// <summary>
    /// A standalone <c>TryAcquire(out var h)</c> must be followed immediately by a <c>using</c>
    /// or a direct return of the handle. Only an annotated Try method lets us restrict disposal
    /// or transfer to the success path, since otherwise even a failed call might produce a handle.
    /// </summary>
    private static bool IsTryAcquireLocalSafelyDisposed(
        IInvocationOperation invocation,
        ILocalSymbol local,
        bool hasTryContract,
        ISymbol containingSymbol,
        KnownSymbols symbols,
        out string? failureMessage)
    {
        failureMessage = null;
        var current = UnwrapSafeParenthesesAndImplicitConversions(invocation);

        // 1. Standalone statement ('TryAcquire(out var h);', '_ = TryAcquire(out var h);', 'var ok = TryAcquire(out var h);')
        //    immediately followed by unconditional disposal with 'using' or
        //    a direct return of the handle, optionally wrapped in a completed task.
        if (TryGetEnclosingStandaloneStatement(current, out var standaloneStmt))
        {
            var next = GetNextStatement(standaloneStmt);
            if (next is null)
            {
                return false;
            }

            if (StatementIsUsingForLocal(next, local, symbols))
            {
                return true;
            }

            return next is IReturnOperation returnOp
                && IsDirectOrFactoryReturnOfLocal(returnOp, local, containingSymbol, symbols, out failureMessage);
        }

        // Branch-only patterns require [NotNullWhen(true)] or [MaybeNullWhen(false)] on the out parameter.
        if (!hasTryContract)
        {
            if (invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean)
            {
                failureMessage = UnannotatedTryMessage;
            }

            return false;
        }

        // Only the rightmost operand can acquire without another condition running after success.
        var negated = false;
        if (current.Parent is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } not)
        {
            negated = true;
            current = not;
        }

        var condition = WalkUpRightmostLogicalChain(current, negated ? BinaryOperatorKind.ConditionalOr : BinaryOperatorKind.ConditionalAnd);
        if (condition.Parent is not IConditionalOperation conditional || conditional.Condition != condition)
        {
            return false;
        }

        // 2. Inline ternary inside 'using': 'using (TryAcquire(out var h) ? h : null)'
        if (conditional.Type is not null)
        {
            return !negated
                && IsReferenceToLocal(conditional.WhenTrue, local, symbols, allowIDisposable: true)
                && IsUsingResource(UnwrapTransparentHandleAncestors(conditional, symbols, allowIDisposable: true));
        }

        // 3. An 'if' must dispose or transfer the handle immediately on success.
        var first = FirstStatementOnSuccess(conditional, negated);
        return StatementDisposesOrTransfersLocal(first, local, containingSymbol, symbols, out failureMessage);
    }

    private static IOperation? FirstStatementOnSuccess(IConditionalOperation ifStatement, bool negated)
    {
        if (!negated)
        {
            return FirstStatement(ifStatement.WhenTrue);
        }

        if (ifStatement.WhenFalse is not null)
        {
            return FirstStatement(ifStatement.WhenFalse);
        }

        // After 'if (!TryAcquire(...)) return;', only success reaches the next statement.
        return BranchAlwaysExits(ifStatement.WhenTrue) ? GetNextStatement(ifStatement) : null;
    }

    // -------------------------------------------------------------------------
    // Entry point 3: Delegates producing or out-returning StateHandle<T>
    // -------------------------------------------------------------------------

    private static void AnalyzeMethodGroup(OperationAnalysisContext context, KnownSymbols symbols)
    {
        var creation = (IDelegateCreationOperation)context.Operation;
        if (creation.Target is not IMethodReferenceOperation methodRef || IsUnevaluated(creation, symbols))
        {
            return;
        }

        // A covariant conversion can hide the handle in the target signature.
        if (CountHandleOutputs(methodRef.Method, symbols) > 0
            || (creation.Type is INamedTypeSymbol { DelegateInvokeMethod: { } invokeMethod }
                && CountHandleOutputs(invokeMethod, symbols) > 0))
        {
            context.ReportDiagnostic(Diagnostic.Create(Rule, creation.Syntax.GetLocation(), DelegateMessage));
        }
    }

    private static int CountHandleOutputs(IMethodSymbol method, KnownSymbols symbols)
    {
        var count = symbols.IsStateHandle(method.ReturnType) || symbols.IsTaskOfStateHandle(method.ReturnType) ? 1 : 0;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind == RefKind.Out && symbols.IsStateHandle(parameter.Type))
            {
                count++;
            }
        }

        return count;
    }

    // -------------------------------------------------------------------------
    // Helpers for checking 'using' and immediate ownership transfer
    // -------------------------------------------------------------------------

    private static IOperation? FirstStatement(IOperation branch) =>
        branch is IBlockOperation block ? block.Operations.FirstOrDefault() : branch;

    private static bool StatementIsUsingForLocal(IOperation statement, ILocalSymbol local, KnownSymbols symbols)
    {
        if (statement is IUsingOperation usingOp)
        {
            return IsReferenceToLocal(usingOp.Resources, local, symbols, allowIDisposable: true)
                || (usingOp.Resources is IVariableDeclarationGroupOperation group
                    && FirstDeclaratorCapturesLocal(group, local, symbols));
        }

        return statement is IUsingDeclarationOperation usingDecl
            && FirstDeclaratorCapturesLocal(usingDecl.DeclarationGroup, local, symbols);
    }

    private static bool StatementDisposesOrTransfersLocal(
        IOperation? statement,
        ILocalSymbol local,
        ISymbol containingSymbol,
        KnownSymbols symbols,
        out string? failureMessage)
    {
        failureMessage = null;
        if (statement is null)
        {
            return false;
        }

        // 'using (h) { ... }', 'using (var lease = h) { ... }', or 'using var _ = h;'
        if (StatementIsUsingForLocal(statement, local, symbols))
        {
            return true;
        }

        // 'return h;' or 'return ValueTask.FromResult(h);' / 'return Task.FromResult(h);' / 'return new ValueTask<...>(h);'
        if (statement is IReturnOperation returnOp)
        {
            return IsDirectOrFactoryReturnOfLocal(returnOp, local, containingSymbol, symbols, out failureMessage);
        }

        // 'outParam = h; return true;'
        if (statement is IExpressionStatementOperation { Operation: ISimpleAssignmentOperation assignment }
            && assignment.Target is IParameterReferenceOperation { Parameter.RefKind: RefKind.Out } paramRef
            && symbols.IsStateHandle(paramRef.Parameter.Type)
            && IsReferenceToLocal(assignment.Value, local, symbols, allowIDisposable: false))
        {
            return IsSafeOutParameterReturn(GetNextStatement(statement), paramRef.Parameter, symbols, out failureMessage);
        }

        return false;
    }

    private static bool IsDirectOrFactoryReturnOfLocal(
        IReturnOperation returnOp,
        ILocalSymbol local,
        ISymbol containingSymbol,
        KnownSymbols symbols,
        out string? failureMessage)
    {
        var referencesLocal =
            IsReferenceToLocal(returnOp.ReturnedValue, local, symbols, allowIDisposable: false)
            || (TryGetHandleFactoryArgument(returnOp.ReturnedValue, symbols, out var argValue)
                && IsReferenceToLocal(argValue, local, symbols, allowIDisposable: false));

        if (!referencesLocal)
        {
            failureMessage = null;
            return false;
        }

        return IsSafeOwnershipTransferReturn(returnOp, containingSymbol, symbols, out failureMessage);
    }

    private static bool FirstDeclaratorCapturesLocal(
        IVariableDeclarationGroupOperation group,
        ILocalSymbol local,
        KnownSymbols symbols)
    {
        if (group.Declarations.Length == 0 || group.Declarations[0].Declarators.Length == 0)
        {
            return false;
        }

        var firstDecl = group.Declarations[0];
        var firstDeclarator = firstDecl.Declarators[0];
        var initValue = firstDeclarator.Initializer?.Value ?? firstDecl.Initializer?.Value;
        return IsReferenceToLocal(initValue, local, symbols, allowIDisposable: true);
    }

    private static bool TryGetEnclosingStandaloneStatement(IOperation expression, out IOperation statement)
    {
        // 'TryAcquire(out var h);'
        if (expression.Parent is IExpressionStatementOperation exprStmt)
        {
            statement = exprStmt;
            return true;
        }

        // '_ = TryAcquire(out var h);' or 'acquired = TryAcquire(out var h);'
        if (expression.Parent is ISimpleAssignmentOperation { Value: var assignedValue } assign
            && assignedValue == expression
            && assign.Target is IDiscardOperation or ILocalReferenceOperation { Local.IsRef: false }
            && assign.Parent is IExpressionStatementOperation assignStmt)
        {
            statement = assignStmt;
            return true;
        }

        // 'var acquired = TryAcquire(out var h);'
        if (TryGetEnclosingVariableDeclaration(expression.Parent, out var declarator, out var group)
            && IsLastDeclaratorInGroup(declarator, group))
        {
            statement = group;
            return true;
        }

        statement = null!;
        return false;
    }

    // -------------------------------------------------------------------------
    // Return & enclosing-cleanup safety helpers
    // -------------------------------------------------------------------------

    private static bool IsSafeOwnershipTransferReturn(
        IReturnOperation returnOp,
        ISymbol containingSymbol,
        KnownSymbols symbols,
        out string? failureMessage,
        bool allowNonThrowingUsingResources = true)
    {
        if (!IsCleanReturn(returnOp, symbols, out failureMessage, allowNonThrowingUsingResources))
        {
            return false;
        }

        var callable = GetEnclosingCallableMethod(returnOp, containingSymbol);
        if (callable is null || !CanTransferOwnership(callable))
        {
            return false;
        }

        if (CountHandleOutputs(callable, symbols) > 1)
        {
            failureMessage = MultipleOutputsMessage;
            return false;
        }

        // A covariant override can hide the handle from callers using the base method.
        for (var current = callable; current is not null; current = current.OverriddenMethod)
        {
            if (!symbols.IsStateHandle(current.ReturnType) && !symbols.IsTaskOfStateHandle(current.ReturnType))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsCleanReturn(
        IReturnOperation returnOp,
        KnownSymbols symbols,
        out string? failureMessage,
        bool allowNonThrowingUsingResources = true)
    {
        if (returnOp.Kind != OperationKind.Return)
        {
            failureMessage = null;
            return false;
        }

        if (IsInsideAnonymousFunction(returnOp))
        {
            failureMessage = DelegateMessage;
            return false;
        }

        if (HasPotentiallyThrowingEnclosingCleanup(returnOp, symbols, allowNonThrowingUsingResources))
        {
            failureMessage = EnclosingCleanupTransferMessage;
            return false;
        }

        failureMessage = null;
        return true;
    }

    private static bool CanTransferOwnership(IMethodSymbol method) =>
        method.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction or MethodKind.ExplicitInterfaceImplementation;

    private static string? GetOutTransferError(IParameterSymbol parameter, KnownSymbols symbols)
    {
        if (parameter.ContainingSymbol is not IMethodSymbol method || !CanTransferOwnership(method)
            || method.ReturnType.SpecialType != SpecialType.System_Boolean)
        {
            return "Only boolean Try methods can transfer a StateHandle through an 'out' parameter";
        }

        return CountHandleOutputs(method, symbols) > 1 ? MultipleOutputsMessage : null;
    }

    private static bool IsSafeOutParameterReturn(
        IOperation? statement,
        IParameterSymbol outParameter,
        KnownSymbols symbols,
        out string? failureMessage)
    {
        failureMessage = GetOutTransferError(outParameter, symbols);
        if (failureMessage is not null)
        {
            return false;
        }

        if (statement is not IReturnOperation returnOp
            || returnOp.ReturnedValue?.ConstantValue is not { HasValue: true, Value: true })
        {
            failureMessage = "Assigning an acquired StateHandle to an 'out' parameter must be followed by 'return true;'";
            return false;
        }

        return IsCleanReturn(returnOp, symbols, out failureMessage);
    }

    private static IMethodSymbol? GetEnclosingCallableMethod(IOperation operation, ISymbol containingSymbol)
    {
        var current = operation.Parent;
        while (current is not null)
        {
            if (current is ILocalFunctionOperation localFunction)
            {
                return localFunction.Symbol;
            }

            if (current is IAnonymousFunctionOperation)
            {
                return null;
            }

            current = current.Parent;
        }

        return containingSymbol as IMethodSymbol;
    }

    private static bool IsInsideAnonymousFunction(IOperation operation)
    {
        var current = operation.Parent;
        while (current is not null)
        {
            if (current is IAnonymousFunctionOperation)
            {
                return true;
            }

            if (current is ILocalFunctionOperation or IMethodBodyOperation or IConstructorBodyOperation)
            {
                return false;
            }

            current = current.Parent;
        }

        return false;
    }

    /// <summary>
    /// Returns true if exiting through <paramref name="operation"/> will run an enclosing
    /// <c>finally</c>, <c>using</c>, <c>await using</c>, or disposable <c>foreach</c> cleanup block
    /// that could throw before the caller receives the handle.
    /// </summary>
    private static bool HasPotentiallyThrowingEnclosingCleanup(
        IOperation operation,
        KnownSymbols symbols,
        bool allowNonThrowingUsingResources)
    {
        var current = operation;
        while (current.Parent is not null)
        {
            var parent = current.Parent;

            if (parent is IAnonymousFunctionOperation or ILocalFunctionOperation or IMethodBodyOperation or IConstructorBodyOperation)
            {
                break;
            }

            if (parent is ITryOperation { Finally.Operations.Length: > 0 } tryOp
                && current != tryOp.Finally)
            {
                return true;
            }

            if (parent is IUsingOperation usingOp
                && (!allowNonThrowingUsingResources || !IsNonThrowingUsingResource(usingOp.Resources, symbols)))
            {
                return true;
            }

            if (parent is IForEachLoopOperation forEachLoop)
            {
                if (forEachLoop.IsAsynchronous)
                {
                    return true;
                }

                // Arrays and strings are lowered to index loops with no enumerator/Dispose()
                // (only unwrap compiler-synthesized conversions so explicit '(IEnumerable<T>)array' still checks Dispose).
                var collection = forEachLoop.Collection;
                while (collection is IConversionOperation { IsImplicit: true } conv)
                {
                    collection = conv.Operand;
                }

                if (collection.Type is IArrayTypeSymbol || collection.Type?.SpecialType == SpecialType.System_String)
                {
                    current = parent;
                    continue;
                }

                if (forEachLoop.Syntax is CommonForEachStatementSyntax forEachSyntax
                    && forEachLoop.SemanticModel is { } semanticModel)
                {
                    var info = semanticModel.GetForEachStatementInfo(forEachSyntax);
                    if (info.DisposeMethod is not null)
                    {
                        return true;
                    }
                }
                else
                {
                    return true;
                }
            }

            if (TryGetContainerStatements(parent, out var statements))
            {
                foreach (var stmt in statements)
                {
                    if (stmt == current)
                    {
                        break;
                    }

                    var preceding = stmt;
                    while (preceding is ILabeledOperation label)
                    {
                        preceding = label.Operation;
                    }

                    if (preceding is IUsingDeclarationOperation usingDecl
                        && (!allowNonThrowingUsingResources || !IsNonThrowingUsingDeclaration(usingDecl.DeclarationGroup, symbols)))
                    {
                        return true;
                    }
                }
            }

            current = parent;
        }

        return false;
    }

    private static bool IsNonThrowingUsingResource(IOperation? resources, KnownSymbols symbols)
    {
        if (resources is IVariableDeclarationGroupOperation group)
        {
            return IsNonThrowingUsingDeclaration(group, symbols);
        }

        return IsKnownSafeResource(resources, symbols);
    }

    private static bool IsNonThrowingUsingDeclaration(IVariableDeclarationGroupOperation group, KnownSymbols symbols)
    {
        foreach (var declaration in group.Declarations)
        {
            foreach (var declarator in declaration.Declarators)
            {
                var initValue = declarator.Initializer?.Value ?? declaration.Initializer?.Value;
                if (!IsKnownSafeResource(initValue, symbols))
                {
                    return false;
                }
            }
        }

        return group.Declarations.Length > 0;
    }

    private static bool IsKnownSafeResource(IOperation? resource, KnownSymbols symbols)
    {
        // A CancellationTokenSource subclass or a timer supplied by a TimeProvider can throw on disposal.
        return resource is not null && (resource.ConstantValue is { HasValue: true, Value: null }
            || symbols.IsStateHandle(resource.Type)
            || (resource is IObjectCreationOperation { Arguments.Length: <= 1 } && symbols.IsCancellationTokenSource(resource.Type))
            || (resource is IInvocationOperation { TargetMethod.Name: "CreateLinkedTokenSource" } factory
                && symbols.IsCancellationTokenSource(factory.TargetMethod.ContainingType)));
    }

    // -------------------------------------------------------------------------
    // Small AST/IOperation navigation helpers
    // -------------------------------------------------------------------------

    private static bool IsUnevaluated(IOperation operation, KnownSymbols symbols)
    {
        var current = operation.Parent;
        while (current is not null)
        {
            if (current is INameOfOperation)
            {
                return true;
            }

            if (current is IAnonymousFunctionOperation)
            {
                var wrapper = current.Parent;
                while (wrapper is IParenthesizedOperation or IDelegateCreationOperation)
                {
                    wrapper = wrapper.Parent;
                }

                if (wrapper is IConversionOperation conv && symbols.IsExpressionTreeType(conv.Type))
                {
                    return true;
                }
            }

            current = current.Parent;
        }

        return false;
    }

    /// <summary>
    /// Walks from a variable initializer to its declarator and the group containing the entire declaration.
    /// </summary>
    private static bool TryGetEnclosingVariableDeclaration(
        IOperation? parent,
        out IVariableDeclaratorOperation declarator,
        out IVariableDeclarationGroupOperation group)
    {
        if (parent is IVariableInitializerOperation initializer
            && initializer.Parent is IVariableDeclaratorOperation decl
            && decl.Parent is IVariableDeclarationOperation declaration
            && declaration.Parent is IVariableDeclarationGroupOperation declGroup)
        {
            declarator = decl;
            group = declGroup;
            return true;
        }

        declarator = null!;
        group = null!;
        return false;
    }

    private static bool TryGetHandleFactoryArgument(
        IOperation? operation,
        KnownSymbols symbols,
        out IOperation argumentValue)
    {
        while (operation is IParenthesizedOperation paren)
        {
            operation = paren.Operand;
        }

        if (operation is IInvocationOperation invocation
            && invocation.Arguments.Length == 1
            && symbols.IsTaskOfStateHandleFromHandleFactory(invocation.Arguments[0]))
        {
            argumentValue = invocation.Arguments[0].Value;
            return true;
        }

        if (operation is IObjectCreationOperation creation
            && creation.Arguments.Length == 1
            && symbols.IsTaskOfStateHandleFromHandleFactory(creation.Arguments[0]))
        {
            argumentValue = creation.Arguments[0].Value;
            return true;
        }

        argumentValue = null!;
        return false;
    }

    private static bool IsNullTaskOfStateHandleFactory(IOperation operation, KnownSymbols symbols)
    {
        if (operation is IObjectCreationOperation { Arguments.Length: 0 } creation
            && symbols.IsValueTaskOfStateHandle(creation.Type))
        {
            return true;
        }

        if (operation is IInvocationOperation invocation && symbols.IsNonAcquiringTaskFactory(invocation))
        {
            return true;
        }

        return TryGetHandleFactoryArgument(operation, symbols, out var argValue)
            && IsNullLiteral(argValue);
    }

    private static bool IsNullLiteral(IOperation? operation)
    {
        var unwrapped = UnwrapImplicitDownward(operation);
        return unwrapped is { ConstantValue: { HasValue: true, Value: null } }
            || unwrapped is IDefaultValueOperation;
    }

    private static IOperation UnwrapTransparentHandleAncestors(
        IOperation operation,
        KnownSymbols symbols,
        bool allowIDisposable)
    {
        var current = operation;
        while (TryStepUpValueWrapper(
            current,
            type => IsAllowedHandleType(type, symbols, allowIDisposable),
            conv => IsSafeHandleConversion(conv, symbols, allowIDisposable),
            out var next))
        {
            current = next;
        }

        return current;
    }

    private static bool TryStepUpValueWrapper(
        IOperation current,
        Func<ITypeSymbol?, bool> isAllowedType,
        Func<IConversionOperation, bool> isAllowedConversion,
        out IOperation next)
    {
        if (current.Parent is IParenthesizedOperation paren)
        {
            next = paren;
            return true;
        }

        if (current.Parent is IConversionOperation conv && isAllowedConversion(conv))
        {
            next = conv;
            return true;
        }

        if (current.Parent is IConditionalAccessOperation condAccess
            && condAccess.WhenNotNull == current
            && isAllowedType(condAccess.Type))
        {
            next = condAccess;
            return true;
        }

        if (current.Parent is ICoalesceOperation coalesce
            && (coalesce.Value == current || coalesce.WhenNull == current)
            && isAllowedType(coalesce.Type))
        {
            next = coalesce;
            return true;
        }

        if (current.Parent is IConditionalOperation cond
            && cond.Type is not null
            && (cond.WhenTrue == current || cond.WhenFalse == current)
            && isAllowedType(cond.Type))
        {
            next = cond;
            return true;
        }

        if (current.Parent is ISwitchExpressionArmOperation arm
            && arm.Value == current
            && arm.Parent is ISwitchExpressionOperation switchExpr
            && isAllowedType(switchExpr.Type))
        {
            next = switchExpr;
            return true;
        }

        next = null!;
        return false;
    }

    private static bool IsSafeConfigureAwait(IInvocationOperation invocation, KnownSymbols symbols)
    {
        if (invocation.TargetMethod.Name != "ConfigureAwait"
            || invocation.Arguments.Length != 1
            || invocation.TargetMethod.Parameters.Length != 1
            || !symbols.IsTaskOfStateHandle(invocation.TargetMethod.ContainingType))
        {
            return false;
        }

        var paramType = invocation.TargetMethod.Parameters[0].Type;
        var argValue = invocation.Arguments[0].Value;

        if (paramType.SpecialType == SpecialType.System_Boolean)
        {
            return argValue.ConstantValue is { HasValue: true, Value: bool };
        }

        // ConfigureAwaitOptions: None (0), ContinueOnCapturedContext (1), ForceYielding (4) are safe;
        // SuppressThrowing (2) throws ArgumentOutOfRangeException on Task<T>.
        if (symbols.IsConfigureAwaitOptions(paramType)
            && argValue.ConstantValue is { HasValue: true, Value: int rawOptions })
        {
            const int SuppressThrowingBit = 2;
            const int ValidNonThrowingMask = 1 | 4;
            return (rawOptions & SuppressThrowingBit) == 0 && (rawOptions & ~ValidNonThrowingMask) == 0;
        }

        return false;
    }

    private static bool IsSafeHandleConversion(IConversionOperation conv, KnownSymbols symbols, bool allowIDisposable)
    {
        if (conv.IsTryCast || conv.Conversion.IsUserDefined || !IsAllowedHandleType(conv.Type, symbols, allowIDisposable))
        {
            return false;
        }

        return conv.Conversion.IsIdentity
            || conv.Conversion.IsImplicit
            || (allowIDisposable && symbols.IsStateHandle(conv.Operand.Type) && symbols.IsIDisposable(conv.Type));
    }

    private static bool IsSafeImplicitConversion(IConversionOperation conv)
    {
        return !conv.IsTryCast
            && !conv.Conversion.IsUserDefined
            && conv.Conversion.IsImplicit
            && conv.Operand.Type?.TypeKind != TypeKind.Dynamic;
    }

    private static bool IsAllowedHandleType(ITypeSymbol? type, KnownSymbols symbols, bool allowIDisposable)
    {
        return symbols.IsStateHandle(type) || (allowIDisposable && symbols.IsIDisposable(type));
    }

    private static IOperation UnwrapSafeParenthesesAndImplicitConversions(IOperation operation)
    {
        var current = operation;
        while (true)
        {
            if (current.Parent is IParenthesizedOperation)
            {
                current = current.Parent;
                continue;
            }

            if (current.Parent is IConversionOperation conv && IsSafeImplicitConversion(conv))
            {
                current = conv;
                continue;
            }

            break;
        }

        return current;
    }

    private static IOperation? UnwrapImplicitDownward(IOperation? operation)
    {
        while (true)
        {
            if (operation is IParenthesizedOperation paren)
            {
                operation = paren.Operand;
                continue;
            }

            if (operation is IConversionOperation conv && IsSafeImplicitConversion(conv))
            {
                operation = conv.Operand;
                continue;
            }

            break;
        }

        return operation;
    }

    private static IOperation UnwrapOutTarget(IOperation operation)
    {
        var current = operation;
        while (true)
        {
            if (current is IConversionOperation conv)
            {
                current = conv.Operand;
                continue;
            }

            if (current is IDeclarationExpressionOperation declExpr)
            {
                current = declExpr.Expression;
                continue;
            }

            break;
        }

        return current;
    }

    private static IOperation WalkUpRightmostLogicalChain(IOperation operation, BinaryOperatorKind operatorKind)
    {
        var current = UnwrapSafeParenthesesAndImplicitConversions(operation);
        while (current.Parent is IBinaryOperation binary
            && binary.OperatorKind == operatorKind
            && binary.RightOperand == current)
        {
            current = UnwrapSafeParenthesesAndImplicitConversions(binary);
        }

        return current;
    }

    private static bool BranchAlwaysExits(IOperation branch)
    {
        if (branch is IReturnOperation { Kind: OperationKind.Return or OperationKind.YieldBreak }
            or IThrowOperation
            or IBranchOperation
            or IExpressionStatementOperation { Operation: IThrowOperation })
        {
            return true;
        }

        if (branch is IBlockOperation block && block.Operations.Length > 0)
        {
            return BranchAlwaysExits(block.Operations[block.Operations.Length - 1]);
        }

        if (branch is IConditionalOperation { Type: null, WhenFalse: not null } ifOp)
        {
            return BranchAlwaysExits(ifOp.WhenTrue) && BranchAlwaysExits(ifOp.WhenFalse);
        }

        return false;
    }

    private static bool IsLastDeclaratorInGroup(IVariableDeclaratorOperation declarator, IVariableDeclarationGroupOperation group)
    {
        if (group.Declarations.Length == 0)
        {
            return false;
        }

        var lastDecl = group.Declarations[group.Declarations.Length - 1];
        return lastDecl.Declarators.Length > 0
            && lastDecl.Declarators[lastDecl.Declarators.Length - 1] == declarator;
    }

    private static bool TryGetContainerStatements(IOperation? container, out ImmutableArray<IOperation> statements)
    {
        if (container is IBlockOperation block)
        {
            statements = block.Operations;
            return true;
        }

        if (container is ISwitchCaseOperation switchCase)
        {
            statements = switchCase.Body;
            return true;
        }

        statements = default;
        return false;
    }

    private static IOperation? GetNextStatement(IOperation statement)
    {
        if (!TryGetContainerStatements(statement.Parent, out var statements))
        {
            return null;
        }

        var index = statements.IndexOf(statement);
        return index >= 0 && index + 1 < statements.Length
            ? statements[index + 1]
            : null;
    }

    private static bool IsReferenceToLocal(IOperation? operation, ILocalSymbol local, KnownSymbols symbols, bool allowIDisposable)
    {
        while (true)
        {
            if (operation is IParenthesizedOperation paren)
            {
                operation = paren.Operand;
                continue;
            }

            if (operation is IConversionOperation conv
                && IsSafeHandleConversion(conv, symbols, allowIDisposable))
            {
                operation = conv.Operand;
                continue;
            }

            break;
        }

        return operation is ILocalReferenceOperation localRef
            && SymbolEqualityComparer.Default.Equals(localRef.Local, local);
    }

    // -------------------------------------------------------------------------
    // Cached compilation symbols
    // -------------------------------------------------------------------------

    private sealed class KnownSymbols(
        INamedTypeSymbol stateHandleType,
        INamedTypeSymbol? iDisposableType,
        INamedTypeSymbol? cancellationTokenSourceType,
        INamedTypeSymbol? configureAwaitOptionsType,
        INamedTypeSymbol? lambdaExpressionType,
        INamedTypeSymbol? taskOfTType,
        INamedTypeSymbol? valueTaskOfTType,
        INamedTypeSymbol? taskType,
        INamedTypeSymbol? valueTaskType,
        INamedTypeSymbol? nullableOfTType)
    {
        public static KnownSymbols? Create(Compilation compilation)
        {
            var stateHandle = compilation.GetTypeByMetadataName("Microsoft.StateKeeper.StateHandle`1");
            if (stateHandle is null)
            {
                return null;
            }

            return new KnownSymbols(
                stateHandle,
                compilation.GetTypeByMetadataName("System.IDisposable"),
                compilation.GetTypeByMetadataName("System.Threading.CancellationTokenSource"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.ConfigureAwaitOptions"),
                compilation.GetTypeByMetadataName("System.Linq.Expressions.LambdaExpression"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask`1"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.Task"),
                compilation.GetTypeByMetadataName("System.Threading.Tasks.ValueTask"),
                compilation.GetTypeByMetadataName("System.Nullable`1"));
        }

        public bool IsExpressionTreeType(ITypeSymbol? type)
        {
            if (lambdaExpressionType is null)
            {
                return false;
            }

            for (var current = type; current is not null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current, lambdaExpressionType))
                {
                    return true;
                }
            }

            return false;
        }

        public bool IsStateHandle(ITypeSymbol? type)
        {
            return type is INamedTypeSymbol named
                && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, stateHandleType);
        }

        public bool IsIDisposable(ITypeSymbol? type)
        {
            return iDisposableType is not null
                && SymbolEqualityComparer.Default.Equals(type, iDisposableType);
        }

        public bool IsCancellationTokenSource(ITypeSymbol? type)
        {
            return cancellationTokenSourceType is not null
                && SymbolEqualityComparer.Default.Equals(type, cancellationTokenSourceType);
        }

        public bool IsConfigureAwaitOptions(ITypeSymbol? type)
        {
            return configureAwaitOptionsType is not null
                && SymbolEqualityComparer.Default.Equals(type, configureAwaitOptionsType);
        }

        public bool IsNonAcquiringTaskFactory(IInvocationOperation invocation)
        {
            if (invocation.TargetMethod.Name is not ("FromCanceled" or "FromException")
                || !this.IsTaskOfStateHandle(invocation.Type))
            {
                return false;
            }

            var containingType = invocation.TargetMethod.ContainingType;
            return (taskType is not null && SymbolEqualityComparer.Default.Equals(containingType, taskType))
                || (valueTaskType is not null && SymbolEqualityComparer.Default.Equals(containingType, valueTaskType));
        }

        public bool IsTaskOfStateHandle(ITypeSymbol? type)
        {
            return this.IsWrapperOfStateHandle(type, taskOfTType, valueTaskOfTType);
        }

        public bool IsValueTaskOfStateHandle(ITypeSymbol? type)
        {
            return this.IsWrapperOfStateHandle(type, valueTaskOfTType, null);
        }

        public bool IsTaskOrNullableTaskOfStateHandle(ITypeSymbol? type)
        {
            return this.IsTaskOfStateHandle(type) || this.IsTaskOfStateHandle(this.UnwrapNullable(type));
        }

        public bool IsValueTaskAsTaskInvocation(IInvocationOperation invocation)
        {
            return invocation.TargetMethod.Name == "AsTask"
                && invocation.Arguments.Length == 0
                && this.IsValueTaskOfStateHandle(invocation.TargetMethod.ContainingType)
                && this.IsTaskOfStateHandle(invocation.Type);
        }

        public bool IsTaskOfStateHandleResultProperty(IPropertyReferenceOperation propRef)
        {
            return propRef.Property.Name == "Result"
                && this.IsTaskOfStateHandle(propRef.Property.ContainingType)
                && this.IsStateHandle(propRef.Type);
        }

        /// <summary>
        /// Matches a completed task created from a handle via <c>Task.FromResult</c>,
        /// <c>ValueTask.FromResult</c>, or the <c>ValueTask</c> result constructor.
        /// </summary>
        public bool IsTaskOfStateHandleFromHandleFactory(IArgumentOperation arg)
        {
            if (this.IsSingleArgValueTaskOfStateHandleConstructor(arg)
                && this.IsStateHandle(arg.Parameter!.Type))
            {
                return true;
            }

            if (arg.Parent is IInvocationOperation invocation
                && invocation.Arguments.Length == 1
                && invocation.TargetMethod.Name == "FromResult"
                && this.IsTaskOfStateHandle(invocation.Type))
            {
                var containingType = invocation.TargetMethod.ContainingType;
                return (taskType is not null && SymbolEqualityComparer.Default.Equals(containingType, taskType))
                    || (valueTaskType is not null && SymbolEqualityComparer.Default.Equals(containingType, valueTaskType));
            }

            return false;
        }

        /// <summary>
        /// Matches a <c>ValueTask</c> constructed from a task that produces a handle.
        /// </summary>
        public bool IsValueTaskFromTaskConstructor(IArgumentOperation arg)
        {
            return this.IsSingleArgValueTaskOfStateHandleConstructor(arg)
                && this.IsTaskOfStateHandle(arg.Parameter!.Type);
        }

        public static bool HasTryContractAttribute(IParameterSymbol parameter)
        {
            foreach (var attr in parameter.GetAttributes())
            {
                if (attr.ConstructorArguments.Length != 1 || attr.AttributeClass is null)
                {
                    continue;
                }

                if (attr.AttributeClass.ContainingNamespace?.ToDisplayString() != "System.Diagnostics.CodeAnalysis")
                {
                    continue;
                }

                var name = attr.AttributeClass.Name;
                if (name == "NotNullWhenAttribute"
                    && attr.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: true })
                {
                    return true;
                }

                if (name == "MaybeNullWhenAttribute"
                    && attr.ConstructorArguments[0] is { Kind: TypedConstantKind.Primitive, Value: false })
                {
                    return true;
                }
            }

            return false;
        }

        private bool IsSingleArgValueTaskOfStateHandleConstructor(IArgumentOperation arg)
        {
            return arg.Parent is IObjectCreationOperation { Arguments.Length: 1 } creation
                && arg.Parameter is not null
                && this.IsValueTaskOfStateHandle(creation.Type);
        }

        private bool IsWrapperOfStateHandle(ITypeSymbol? type, INamedTypeSymbol? def1, INamedTypeSymbol? def2)
        {
            if (type is not INamedTypeSymbol named || named.TypeArguments.Length != 1)
            {
                return false;
            }

            var matchesDef =
                (def1 is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, def1))
                || (def2 is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, def2));

            return matchesDef && this.IsStateHandle(named.TypeArguments[0]);
        }

        private ITypeSymbol? UnwrapNullable(ITypeSymbol? type)
        {
            if (nullableOfTType is not null
                && type is INamedTypeSymbol named
                && named.TypeArguments.Length == 1
                && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, nullableOfTType))
            {
                return named.TypeArguments[0];
            }

            return null;
        }
    }
}
