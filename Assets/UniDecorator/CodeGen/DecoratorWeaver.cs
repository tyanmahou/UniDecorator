using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Unity.CompilationPipeline.Common.Diagnostics;

namespace UniDecorator.CodeGen
{
    /// <summary>
    /// The generic weaver. For every method carrying a DecoratorAttribute:
    ///
    ///   1. The original body is moved to a generated private method.
    ///   2. The attribute's single Decorate(InvocationContext) body is
    ///      inlined into a shell that keeps the original name/signature.
    ///   3. Every InvocationContext placeholder use is replaced with
    ///      direct IL: Proceed becomes a call to the moved body, argument
    ///      and result accesses become reads/writes of the shell's
    ///      parameters and result local, and method information becomes
    ///      baked constants.
    ///
    /// No delegate, closure, argument array or context object is allocated
    /// and no reflection is emitted. Multiple decorators on one method are
    /// chained outermost-first, like Python.
    /// </summary>
    internal sealed class DecoratorWeaver
    {
        private const string DecoratorBaseFullName = "UniDecorator.DecoratorAttribute";

        private readonly ModuleDefinition _module;
        private readonly List<DiagnosticMessage> _messages;
        private int _counter;
        private MethodReference _getTypeFromHandle;

        /// <summary>
        /// True when a method failed after weaving had already started
        /// mutating the module. The caller must discard the whole assembly
        /// in that case instead of returning a half-woven one.
        /// </summary>
        public bool HasFatalError { get; private set; }

        public DecoratorWeaver(ModuleDefinition module, List<DiagnosticMessage> messages)
        {
            _module = module;
            _messages = messages;
        }

        public bool Process()
        {
            var changed = false;
            var types = new List<TypeDefinition>();
            CollectTypes(_module.Types, types);
            foreach (var type in types)
            {
                foreach (var method in type.Methods.ToList())
                {
                    var mutated = false;
                    try
                    {
                        if (ProcessMethod(method, () => mutated = true))
                            changed = true;
                    }
                    catch (Exception e)
                    {
                        AddMessage(DiagnosticType.Error,
                            "UniDecorator: failed to weave " + method.FullName + ": " +
                            (e is InvalidOperationException ? e.Message : e.ToString()));
                        if (mutated)
                        {
                            // The module is partially mutated; stop here and
                            // let the caller discard the whole assembly.
                            HasFatalError = true;
                            return changed;
                        }
                    }
                }
            }
            return changed;
        }

        private static void CollectTypes(IEnumerable<TypeDefinition> source, List<TypeDefinition> sink)
        {
            foreach (var type in source)
            {
                sink.Add(type);
                CollectTypes(type.NestedTypes, sink);
            }
        }

        // ------------------------------------------------------------------
        // Method processing
        // ------------------------------------------------------------------

        private bool ProcessMethod(MethodDefinition method, Action onMutationStarted)
        {
            var attributes = method.CustomAttributes.Where(IsDecoratorAttribute).ToList();
            if (attributes.Count == 0)
                return false;
            if (method.IsConstructor || !method.HasBody)
            {
                AddMessage(DiagnosticType.Warning,
                    "UniDecorator: skipping " + method.FullName +
                    ": constructors and abstract/extern methods cannot be decorated.");
                return false;
            }

            if (!CheckSupported(method))
                return false;

            var attributeDefs = attributes.Select(a => a.AttributeType.Resolve()).ToList();

            // Resolve and validate every decorator before touching the
            // method, so a bad decorator leaves the method untouched.
            var plans = new List<DecoratePlan>();
            for (var i = 0; i < attributes.Count; i++)
            {
                var decorate = ResolveDecorate(attributeDefs[i],
                    out var sawNonPublic, out var sawOtherForm);
                if (decorate == null)
                {
                    if (sawNonPublic)
                    {
                        AddMessage(DiagnosticType.Error,
                            "UniDecorator: " + attributeDefs[i].FullName +
                            ".Decorate(InvocationContext) must be public.");
                    }
                    else if (sawOtherForm)
                    {
                        AddMessage(DiagnosticType.Error,
                            "UniDecorator: " + attributeDefs[i].FullName +
                            " defines a Decorate method with an unsupported signature. " +
                            "Define exactly: public override void Decorate(InvocationContext ctx)");
                    }
                    else
                    {
                        AddMessage(DiagnosticType.Error,
                            "UniDecorator: " + attributeDefs[i].FullName +
                            " does not define Decorate. Define exactly: " +
                            "public override void Decorate(InvocationContext ctx)");
                    }
                    return false;
                }
                plans.Add(BuildPlan(decorate, method, attributeDefs[i]));
            }

            onMutationStarted();
            var current = MoveBody(method);
            for (var i = attributes.Count - 1; i >= 0; i--)
            {
                var shell = i == 0
                    ? method
                    : CreateShell(method, "__decorator_wrapper_" + Sanitize(method.Name) + "_" + i);
                var field = CreateAttributeField(method.DeclaringType, method, attributeDefs[i], i);
                EmitWrapper(shell, current, plans[i], field, attributes[i], attributeDefs[i], method);
                current = shell;
            }
            return true;
        }

        private bool CheckSupported(MethodDefinition method)
        {
            string reason = null;
            if (method.HasGenericParameters)
                reason = "generic methods are not supported";
            else if (method.DeclaringType.HasGenericParameters ||
                     (method.DeclaringType.DeclaringType != null &&
                      method.DeclaringType.DeclaringType.HasGenericParameters))
                reason = "methods on generic types are not supported";
            else if (method.ReturnType.IsByReference)
                reason = "ref return values are not supported";
            else if (method.DeclaringType.IsValueType)
                reason = "methods on structs are not supported";
            else if (method.Parameters.Any(p => p.ParameterType.IsByReference))
                reason = "ref/out parameters are not supported";
            else if (method.CustomAttributes.Any(a =>
                         a.AttributeType.Name == "AsyncStateMachineAttribute" ||
                         a.AttributeType.Name == "IteratorStateMachineAttribute"))
                reason = "async/iterator methods are not supported (their exceptions do not surface synchronously)";

            if (reason == null)
                return true;
            AddMessage(DiagnosticType.Warning,
                "UniDecorator: skipping " + method.FullName + ": " + reason + ".");
            return false;
        }

        private bool IsDecoratorAttribute(CustomAttribute attribute)
        {
            try
            {
                var def = attribute.AttributeType.Resolve();
                while (def != null)
                {
                    if (def.FullName == DecoratorBaseFullName)
                        return true;
                    def = def.BaseType != null ? def.BaseType.Resolve() : null;
                }
            }
            catch
            {
                // Unresolvable attribute types are not ours.
            }
            return false;
        }

        // ------------------------------------------------------------------
        // Body moving (the original body becomes a generated method)
        // ------------------------------------------------------------------

        private MethodDefinition MoveBody(MethodDefinition source)
        {
            var attrs = MethodAttributes.Assembly | MethodAttributes.HideBySig;
            if (source.IsStatic)
                attrs |= MethodAttributes.Static;
            var copy = new MethodDefinition(
                "__decorated_" + Sanitize(source.Name) + "_" + _counter++,
                attrs, source.ReturnType)
            {
                ImplAttributes = source.ImplAttributes,
                CallingConvention = source.CallingConvention,
                HasThis = source.HasThis,
            };
            foreach (var p in source.Parameters)
            {
                var np = new ParameterDefinition(p.Name, p.Attributes, p.ParameterType);
                if (p.HasConstant)
                    np.Constant = p.Constant;
                np.MarshalInfo = p.MarshalInfo;
                copy.Parameters.Add(np);
            }
            source.DeclaringType.Methods.Add(copy);

            var srcBody = source.Body;
            var dstBody = new MethodBody(copy);
            copy.Body = dstBody;
            dstBody.InitLocals = srcBody.InitLocals;
            dstBody.MaxStackSize = srcBody.MaxStackSize;

            var varMap = new Dictionary<VariableDefinition, VariableDefinition>();
            foreach (var v in srcBody.Variables)
            {
                var nv = new VariableDefinition(v.VariableType);
                dstBody.Variables.Add(nv);
                varMap[v] = nv;
            }
            var paramMap = new Dictionary<ParameterDefinition, ParameterDefinition>();
            for (var i = 0; i < source.Parameters.Count; i++)
                paramMap[source.Parameters[i]] = copy.Parameters[i];

            var instrMap = new Dictionary<Instruction, Instruction>();
            foreach (var ins in srcBody.Instructions)
            {
                var ni = CreateShellInstruction(ins);
                instrMap[ins] = ni;
                dstBody.Instructions.Add(ni);
            }
            foreach (var ins in srcBody.Instructions)
                instrMap[ins].Operand = MapOperand(ins.Operand, instrMap, varMap, paramMap, srcBody, dstBody);

            foreach (var h in srcBody.ExceptionHandlers)
            {
                dstBody.ExceptionHandlers.Add(new ExceptionHandler(h.HandlerType)
                {
                    TryStart = MapInstr(h.TryStart, instrMap),
                    TryEnd = MapInstr(h.TryEnd, instrMap),
                    HandlerStart = MapInstr(h.HandlerStart, instrMap),
                    HandlerEnd = MapInstr(h.HandlerEnd, instrMap),
                    FilterStart = MapInstr(h.FilterStart, instrMap),
                    CatchType = h.CatchType,
                });
            }
            return copy;
        }

        private static Instruction MapInstr(Instruction ins, Dictionary<Instruction, Instruction> map)
        {
            return ins == null ? null : map[ins];
        }

        // Instruction.Create(OpCode) throws for any opcode that takes an
        // operand, so the shell instruction must be created through the
        // overload matching the original operand's kind. The operand is
        // replaced with the mapped one in the second pass of MoveBody.
        private static Instruction CreateShellInstruction(Instruction ins)
        {
            switch (ins.Operand)
            {
                case null:
                    return Instruction.Create(ins.OpCode);
                case Instruction i:
                    return Instruction.Create(ins.OpCode, i);
                case Instruction[] a:
                    return Instruction.Create(ins.OpCode, a);
                case MethodReference m:
                    return Instruction.Create(ins.OpCode, m);
                case FieldReference f:
                    return Instruction.Create(ins.OpCode, f);
                case TypeReference t:
                    return Instruction.Create(ins.OpCode, t);
                case VariableDefinition v:
                    return Instruction.Create(ins.OpCode, v);
                case ParameterDefinition p:
                    return Instruction.Create(ins.OpCode, p);
                case CallSite c:
                    return Instruction.Create(ins.OpCode, c);
                case string s:
                    return Instruction.Create(ins.OpCode, s);
                case long l:
                    return Instruction.Create(ins.OpCode, l);
                case int n:
                    return Instruction.Create(ins.OpCode, n);
                case float f32:
                    return Instruction.Create(ins.OpCode, f32);
                case double f64:
                    return Instruction.Create(ins.OpCode, f64);
                case sbyte sb:
                    return Instruction.Create(ins.OpCode, sb);
                case byte b:
                    return Instruction.Create(ins.OpCode, (sbyte)b);
                default:
                    throw new InvalidOperationException(
                        "unsupported operand type: " + ins.Operand.GetType().FullName);
            }
        }

        private static object MapOperand(
            object operand,
            Dictionary<Instruction, Instruction> instrMap,
            Dictionary<VariableDefinition, VariableDefinition> varMap,
            Dictionary<ParameterDefinition, ParameterDefinition> paramMap,
            MethodBody srcBody, MethodBody dstBody)
        {
            if (operand == null)
                return null;
            if (operand is Instruction ins)
                return instrMap[ins];
            if (operand is Instruction[] arr)
                return arr.Select(a => instrMap[a]).ToArray();
            if (operand is VariableDefinition vd)
                return varMap[vd];
            if (operand is ParameterDefinition pd)
                return pd == srcBody.ThisParameter ? dstBody.ThisParameter : paramMap[pd];
            // Type/method/field references, strings and constants are
            // module-scoped and can be reused as-is. References to the
            // source method itself keep pointing at the public wrapper,
            // so recursive calls go through the decorator (Python-like).
            return operand;
        }

        private MethodDefinition CreateShell(MethodDefinition source, string name)
        {
            var attrs = MethodAttributes.Assembly | MethodAttributes.HideBySig;
            if (source.IsStatic)
                attrs |= MethodAttributes.Static;
            var shell = new MethodDefinition(name, attrs, source.ReturnType)
            {
                HasThis = source.HasThis,
            };
            foreach (var p in source.Parameters)
                shell.Parameters.Add(new ParameterDefinition(p.Name, p.Attributes, p.ParameterType));
            source.DeclaringType.Methods.Add(shell);
            return shell;
        }

        // ------------------------------------------------------------------
        // Decorate resolution and placeholder planning
        //
        // A decorator defines exactly one method:
        //
        //     public override void Decorate(InvocationContext ctx)
        //
        // The body is validated and planned before the target method is
        // touched, so a bad decorator leaves the assembly unchanged.
        // ------------------------------------------------------------------

        private const string InvocationContextTypeName = "UniDecorator.InvocationContext";
        private const string ArgumentListTypeName = "UniDecorator.ArgumentList";
        private const string ArgumentContextTypeName = "UniDecorator.ArgumentContext";
        private const string EnumeratorTypeName = "UniDecorator.ArgumentList/Enumerator";

        private enum PlaceholderKind
        {
            Proceed,
            Args,
            ListCount,
            ListItem,
            GetEnumerator,
            EnumeratorMoveNext,
            EnumeratorCurrent,
            ArgIndex,
            ArgName,
            ArgType,
            ArgTypeName,
            ArgGet,
            ArgSet,
            GetResult,
            SetResult,
            MethodName,
            DeclaringTypeName,
            MethodFullName,
        }

        // Where an ArgumentContext value came from. A constant origin
        // (Args[0] / Args["name"]) is validated at weave time; a variable
        // origin (Args[i] / foreach) becomes a runtime switch.
        private enum OriginKind
        {
            Constant,
            Variable,
            Unknown,
        }

        private struct Origin : IEquatable<Origin>
        {
            public OriginKind Kind;
            public int Index;

            public bool Equals(Origin other)
            {
                return Kind == other.Kind && Index == other.Index;
            }

            public override bool Equals(object obj)
            {
                return obj is Origin other && Equals(other);
            }

            public override int GetHashCode()
            {
                return ((int)Kind * 397) ^ Index;
            }
        }

        private sealed class PlaceholderPlan
        {
            public PlaceholderKind Kind;
            public Instruction Receiver;
            public int ReceiverIndex;
            public VariableDefinition ReceiverLocal;
            public Instruction Call;
            public int ArgIndex = -1; // ListItem: -1 = variable index
            public bool IsNameIndexer;
            public TypeReference ValueType; // T of ArgGet/ArgSet/GetResult/SetResult
            public HashSet<Origin> Origins; // ArgumentContext uses only
        }

        private sealed class DecoratePlan
        {
            public MethodDefinition Definition;
            public readonly List<PlaceholderPlan> Placeholders = new List<PlaceholderPlan>();
            public readonly Dictionary<Instruction, PlaceholderPlan> ByReceiver =
                new Dictionary<Instruction, PlaceholderPlan>();
            public readonly Dictionary<Instruction, PlaceholderPlan> ByCall =
                new Dictionary<Instruction, PlaceholderPlan>();
            // get_Args calls consumed as the receiver of an ArgumentList
            // placeholder (ctx.Args.Count, ctx.Args[0], foreach).
            public readonly HashSet<Instruction> ListReceiverCalls = new HashSet<Instruction>();
            public readonly HashSet<Instruction> Removed = new HashSet<Instruction>();
        }

        private MethodDefinition ResolveDecorate(TypeDefinition attributeDef,
            out bool sawNonPublic, out bool sawOtherForm)
        {
            sawNonPublic = false;
            sawOtherForm = false;
            MethodDefinition found = null;
            for (var t = attributeDef; t != null && t.FullName != "System.Attribute"; t = BaseDefinition(t))
            {
                foreach (var def in t.Methods)
                {
                    if (def.Name != "Decorate" || def.IsStatic || def.IsConstructor)
                        continue;
                    var exact = !def.HasGenericParameters &&
                        def.ReturnType.FullName == "System.Void" &&
                        def.Parameters.Count == 1 &&
                        def.Parameters[0].ParameterType.FullName == InvocationContextTypeName;
                    if (!exact)
                    {
                        // The abstract base declaration is the exact form;
                        // any other Decorate overload is unsupported for now
                        // (a future typed form would be recognized here).
                        sawOtherForm = true;
                        continue;
                    }
                    if (!def.IsPublic)
                    {
                        sawNonPublic = true;
                        continue;
                    }
                    // Most-derived override wins; the abstract declaration
                    // on DecoratorAttribute itself is only a fallback that
                    // BuildPlan rejects for having no body.
                    if (found == null)
                        found = def;
                }
            }
            if (sawOtherForm || sawNonPublic)
                return null;
            return found;
        }

        private static TypeDefinition BaseDefinition(TypeDefinition type)
        {
            try
            {
                return type.BaseType != null ? type.BaseType.Resolve() : null;
            }
            catch
            {
                return null;
            }
        }

        private DecoratePlan BuildPlan(MethodDefinition decorate, MethodDefinition target,
            TypeDefinition attributeDef)
        {
            if (!decorate.HasBody)
                throw new InvalidOperationException(
                    attributeDef.FullName + ".Decorate has no body (abstract or extern).");
            if (decorate.CustomAttributes.Any(a =>
                    a.AttributeType.Name == "AsyncStateMachineAttribute" ||
                    a.AttributeType.Name == "IteratorStateMachineAttribute"))
                throw new InvalidOperationException(
                    attributeDef.FullName + ".Decorate must not be async or an iterator; " +
                    "the context cannot be held across a suspension point.");

            var plan = new DecoratePlan { Definition = decorate };
            var instructions = decorate.Body.Instructions.ToList();

            for (var i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if (!TryGetPlaceholder(ins, out var kind, out var valueType, out var firstParamType))
                    continue;

                var argCount = kind == PlaceholderKind.ListItem ||
                               kind == PlaceholderKind.ArgSet ||
                               kind == PlaceholderKind.SetResult ? 1 : 0;
                if (!ParseReceiver(plan, instructions, i, kind, argCount, decorate,
                        out var receiver, out var receiverIndex, out var receiverLocal,
                        out var argStart))
                    throw new InvalidOperationException(
                        "could not locate the placeholder receiver of " + kind +
                        " in " + attributeDef.FullName + ".Decorate. Use the context " +
                        "directly, e.g. ctx.Proceed() or ctx.Args[0].Get<T>().");

                var placeholder = new PlaceholderPlan
                {
                    Kind = kind,
                    Receiver = receiver,
                    ReceiverIndex = receiverIndex,
                    ReceiverLocal = receiverLocal,
                    Call = ins,
                    ValueType = valueType,
                };
                // Receiver loads disappear; a get_Args receiver call is
                // replaced by a nop through its own placeholder plan.
                if (!plan.ByCall.ContainsKey(receiver))
                    plan.Removed.Add(receiver);
                if (IsListKind(kind) && plan.ByCall.ContainsKey(receiver))
                    plan.ListReceiverCalls.Add(receiver);

                if (kind == PlaceholderKind.ListItem)
                    PlanListItem(placeholder, instructions, argStart, i,
                        firstParamType, target, attributeDef, plan);
                else if (kind == PlaceholderKind.GetResult || kind == PlaceholderKind.SetResult)
                    ValidateResultAccess(placeholder, target, attributeDef);

                plan.Placeholders.Add(placeholder);
                plan.ByReceiver[placeholder.Receiver] = placeholder;
                plan.ByCall[placeholder.Call] = placeholder;
            }

            ComputeOrigins(plan, instructions, decorate, target, attributeDef);
            ValidatePlaceholderUses(plan, instructions, decorate, attributeDef);
            ValidateAccessibility(plan, instructions, attributeDef);
            return plan;
        }

        private static bool IsListKind(PlaceholderKind kind)
        {
            return kind == PlaceholderKind.ListCount ||
                   kind == PlaceholderKind.ListItem ||
                   kind == PlaceholderKind.GetEnumerator;
        }

        private static bool IsArgKind(PlaceholderKind kind)
        {
            return kind == PlaceholderKind.ArgIndex ||
                   kind == PlaceholderKind.ArgName ||
                   kind == PlaceholderKind.ArgType ||
                   kind == PlaceholderKind.ArgTypeName ||
                   kind == PlaceholderKind.ArgGet ||
                   kind == PlaceholderKind.ArgSet;
        }

        // Locates the receiver expression of a placeholder call. The
        // receiver is a context/list/argument/enumerator local load, or a
        // get_Args call for ctx.Args.Count / ctx.Args[i] / foreach.
        private static bool ParseReceiver(DecoratePlan plan, List<Instruction> instructions,
            int callIndex, PlaceholderKind kind, int argCount, MethodDefinition decorate,
            out Instruction receiver, out int receiverIndex, out VariableDefinition receiverLocal,
            out int argStart)
        {
            receiver = null;
            receiverIndex = -1;
            receiverLocal = null;
            argStart = -1;

            var start = FindExpressionStart(instructions, callIndex, argCount + 1);
            if (start >= 0 && TryParseReceiverAt(plan, instructions, start, callIndex, kind,
                    decorate, out receiver, out receiverIndex, out receiverLocal, out argStart))
                return true;

            // Linear stack accounting breaks down when an argument
            // expression contains branches (e.g. a conditional value or
            // index). Every placeholder receiver load is either consumed
            // by a placeholder call or is an assignment/copy, and nested
            // placeholders are planned before the enclosing call, so the
            // earliest unconsumed receiver candidate before this call is
            // its receiver.
            for (var j = 0; j < callIndex; j++)
            {
                var candidate = instructions[j];
                if (plan.ByReceiver.ContainsKey(candidate))
                    continue;
                var next = j + 1 < instructions.Count ? instructions[j + 1] : null;
                if (next != null && (IsPlaceholderStore(next, decorate) ||
                    (next.OpCode == OpCodes.Initobj &&
                     next.Operand is TypeReference initType && IsPlaceholderType(initType))))
                    continue;
                if (IsListKind(kind))
                {
                    if (IsListLoad(candidate, decorate))
                    {
                        receiver = candidate;
                        receiverIndex = j;
                        receiverLocal = LoadedVariable(candidate, decorate);
                        argStart = j + 1;
                        return true;
                    }
                    if (plan.ByCall.TryGetValue(candidate, out var producer) &&
                        producer.Kind == PlaceholderKind.Args &&
                        !plan.ListReceiverCalls.Contains(candidate))
                    {
                        receiver = candidate;
                        receiverIndex = j;
                        receiverLocal = null;
                        argStart = j + 1;
                        return true;
                    }
                    continue;
                }
                var matches = IsArgKind(kind)
                    ? IsArgLoad(candidate, decorate)
                    : kind == PlaceholderKind.EnumeratorMoveNext ||
                      kind == PlaceholderKind.EnumeratorCurrent
                        ? IsEnumeratorLoad(candidate, decorate)
                        : IsContextLoad(candidate, decorate);
                if (!matches)
                    continue;
                receiver = candidate;
                receiverIndex = j;
                receiverLocal = LoadedVariable(candidate, decorate);
                argStart = j + 1;
                return true;
            }
            return false;
        }

        private static bool TryParseReceiverAt(DecoratePlan plan, List<Instruction> instructions,
            int start, int callIndex, PlaceholderKind kind, MethodDefinition decorate,
            out Instruction receiver, out int receiverIndex, out VariableDefinition receiverLocal,
            out int argStart)
        {
            receiver = null;
            receiverIndex = -1;
            receiverLocal = null;
            argStart = -1;
            var first = instructions[start];

            if (IsListKind(kind))
            {
                if (IsListLoad(first, decorate))
                {
                    receiver = first;
                    receiverIndex = start;
                    receiverLocal = LoadedVariable(first, decorate);
                    argStart = start + 1;
                    return true;
                }
                // ctx.Args.<member>: context load followed by get_Args.
                if (IsContextLoad(first, decorate) && start + 1 < callIndex &&
                    plan.ByCall.TryGetValue(instructions[start + 1], out var producer) &&
                    producer.Kind == PlaceholderKind.Args)
                {
                    receiver = instructions[start + 1];
                    receiverIndex = start + 1;
                    argStart = start + 2;
                    return true;
                }
                return false;
            }

            var matches = IsArgKind(kind)
                ? IsArgLoad(first, decorate)
                : kind == PlaceholderKind.EnumeratorMoveNext ||
                  kind == PlaceholderKind.EnumeratorCurrent
                    ? IsEnumeratorLoad(first, decorate)
                    : IsContextLoad(first, decorate);
            if (!matches)
                return false;
            receiver = first;
            receiverIndex = start;
            receiverLocal = LoadedVariable(first, decorate);
            argStart = start + 1;
            return true;
        }

        private static void PlanListItem(PlaceholderPlan placeholder, List<Instruction> instructions,
            int argStart, int callIndex, TypeReference firstParamType,
            MethodDefinition target, TypeDefinition attributeDef, DecoratePlan plan)
        {
            var single = TryFindExpressionEnd(instructions, argStart, 1, out var argEnd) &&
                         argEnd == argStart + 1;
            var first = argStart < callIndex ? instructions[argStart] : null;

            if (firstParamType != null && firstParamType.FullName == "System.String")
            {
                placeholder.IsNameIndexer = true;
                if (!single || first == null || first.OpCode != OpCodes.Ldstr)
                    throw new InvalidOperationException(
                        "the argument name passed to ctx.Args[...] in " +
                        attributeDef.FullName + ".Decorate must be a string constant.");
                var name = (string)first.Operand;
                placeholder.ArgIndex = -1;
                for (var i = 0; i < target.Parameters.Count; i++)
                    if (target.Parameters[i].Name == name)
                        placeholder.ArgIndex = i;
                if (placeholder.ArgIndex < 0)
                    throw new InvalidOperationException(
                        attributeDef.FullName + ".Decorate accesses argument '" + name +
                        "', but " + target.FullName + " has no parameter with that name.");
                plan.Removed.Add(first);
            }
            else if (single && first != null && TryGetIntConstant(first, out var index))
            {
                if (index < 0 || index >= target.Parameters.Count)
                    throw new InvalidOperationException(
                        attributeDef.FullName + ".Decorate accesses argument " + index +
                        ", but " + target.FullName + " has " + target.Parameters.Count +
                        " parameter(s).");
                placeholder.ArgIndex = index;
                // The constant stays on the stack as the argument index.
            }
            // Otherwise the index is a variable expression: it stays in the
            // transplanted body and accesses become switches.
        }

        private static void ValidateResultAccess(PlaceholderPlan placeholder,
            MethodDefinition target, TypeDefinition attributeDef)
        {
            if (target.ReturnType.FullName == "System.Void")
                throw new InvalidOperationException(
                    attributeDef.FullName + ".Decorate uses " + placeholder.Kind +
                    ", but " + target.FullName + " returns void.");
            var ok = placeholder.Kind == PlaceholderKind.GetResult
                ? CanRead(target.ReturnType, placeholder.ValueType)
                : CanWrite(placeholder.ValueType, target.ReturnType);
            if (!ok)
                throw new InvalidOperationException(
                    attributeDef.FullName + ".Decorate uses " + placeholder.Kind + "<" +
                    placeholder.ValueType.FullName + ">, but " + target.FullName +
                    " returns " + target.ReturnType.FullName + ".");
        }

        // Forward dataflow over ArgumentContext locals: which argument(s)
        // can each local refer to at each instruction? Constant origins are
        // type-checked at weave time; variable origins switch at runtime.
        private static void ComputeOrigins(DecoratePlan plan, List<Instruction> instructions,
            MethodDefinition decorate, MethodDefinition target, TypeDefinition attributeDef)
        {
            var count = instructions.Count;
            var indexOf = new Dictionary<Instruction, int>();
            for (var i = 0; i < count; i++)
                indexOf[instructions[i]] = i;

            var successors = new List<int>[count];
            for (var i = 0; i < count; i++)
                successors[i] = Successors(instructions, i, indexOf);
            foreach (var handler in decorate.Body.ExceptionHandlers)
            {
                var handlerStart = HandlerIndex(handler.FilterStart ?? handler.HandlerStart, indexOf);
                if (handlerStart < 0)
                    continue;
                var tryStart = HandlerIndex(handler.TryStart, indexOf);
                var tryEnd = HandlerIndex(handler.TryEnd, indexOf);
                if (tryStart < 0)
                    continue;
                if (tryEnd < 0)
                    tryEnd = count;
                for (var i = tryStart; i < tryEnd && i < count; i++)
                    if (!successors[i].Contains(handlerStart))
                        successors[i].Add(handlerStart);
                if (handler.FilterStart != null)
                {
                    var filterStart = HandlerIndex(handler.FilterStart, indexOf);
                    var realHandler = HandlerIndex(handler.HandlerStart, indexOf);
                    if (filterStart >= 0 && realHandler >= 0 &&
                        !successors[filterStart].Contains(realHandler))
                        successors[filterStart].Add(realHandler);
                }
            }

            var states = new Dictionary<VariableDefinition, HashSet<Origin>>[count];
            for (var i = 0; i < count; i++)
                states[i] = new Dictionary<VariableDefinition, HashSet<Origin>>();
            var work = new Queue<int>();
            var queued = new bool[count];
            var reached = new bool[count];
            if (count > 0)
            {
                work.Enqueue(0);
                queued[0] = true;
                reached[0] = true;
            }
            while (work.Count > 0)
            {
                var i = work.Dequeue();
                queued[i] = false;
                var state = CloneState(states[i]);
                ApplyStore(plan, instructions, i, decorate, state);
                foreach (var next in successors[i])
                {
                    var changed = MergeState(states[next], state);
                    if ((!reached[next] || changed) && !queued[next])
                    {
                        reached[next] = true;
                        work.Enqueue(next);
                        queued[next] = true;
                    }
                }
            }

            foreach (var placeholder in plan.Placeholders)
            {
                if (!IsArgKind(placeholder.Kind))
                    continue;
                HashSet<Origin> origins = null;
                if (placeholder.ReceiverLocal != null &&
                    placeholder.ReceiverIndex >= 0 && placeholder.ReceiverIndex < count)
                    states[placeholder.ReceiverIndex].TryGetValue(placeholder.ReceiverLocal, out origins);
                if (origins == null || origins.Count == 0 ||
                    origins.Any(o => o.Kind == OriginKind.Unknown))
                    throw new InvalidOperationException(
                        "an ArgumentContext in " + attributeDef.FullName + ".Decorate is " +
                        "used before it is assigned from ctx.Args[...] or a foreach " +
                        "over ctx.Args, or in a shape the weaver cannot track.");
                placeholder.Origins = new HashSet<Origin>(origins);

                if (placeholder.Kind != PlaceholderKind.ArgGet &&
                    placeholder.Kind != PlaceholderKind.ArgSet)
                    continue;
                if (!origins.All(o => o.Kind == OriginKind.Constant))
                    continue; // variable origin: runtime switch checks
                foreach (var origin in origins)
                {
                    var paramType = target.Parameters[origin.Index].ParameterType;
                    var ok = placeholder.Kind == PlaceholderKind.ArgGet
                        ? CanRead(paramType, placeholder.ValueType)
                        : CanWrite(placeholder.ValueType, paramType);
                    if (!ok)
                        throw new InvalidOperationException(
                            attributeDef.FullName + ".Decorate uses " +
                            (placeholder.Kind == PlaceholderKind.ArgGet ? "Get" : "Set") + "<" +
                            placeholder.ValueType.FullName + "> for argument " +
                            origin.Index + " ('" + target.Parameters[origin.Index].Name +
                            "') of " + target.FullName +
                            ", whose type is " + paramType.FullName + ".");
                }
            }
        }

        private static int HandlerIndex(Instruction ins, Dictionary<Instruction, int> indexOf)
        {
            return ins != null && indexOf.TryGetValue(ins, out var index) ? index : -1;
        }

        private static List<int> Successors(List<Instruction> instructions, int i,
            Dictionary<Instruction, int> indexOf)
        {
            var result = new List<int>();
            var ins = instructions[i];
            void Add(Instruction target)
            {
                if (target != null && indexOf.TryGetValue(target, out var index) &&
                    !result.Contains(index))
                    result.Add(index);
            }
            switch (ins.OpCode.FlowControl)
            {
                case FlowControl.Branch:
                    Add(ins.Operand as Instruction);
                    break;
                case FlowControl.Cond_Branch:
                    if (ins.Operand is Instruction[] targets)
                        foreach (var target in targets)
                            Add(target);
                    else
                        Add(ins.Operand as Instruction);
                    if (i + 1 < instructions.Count)
                        result.Add(i + 1);
                    break;
                case FlowControl.Return:
                case FlowControl.Throw:
                    break;
                default:
                    if (i + 1 < instructions.Count)
                        result.Add(i + 1);
                    break;
            }
            return result;
        }

        private static Dictionary<VariableDefinition, HashSet<Origin>> CloneState(
            Dictionary<VariableDefinition, HashSet<Origin>> state)
        {
            var clone = new Dictionary<VariableDefinition, HashSet<Origin>>();
            foreach (var pair in state)
                clone[pair.Key] = new HashSet<Origin>(pair.Value);
            return clone;
        }

        private static bool MergeState(Dictionary<VariableDefinition, HashSet<Origin>> into,
            Dictionary<VariableDefinition, HashSet<Origin>> from)
        {
            var changed = false;
            foreach (var pair in from)
            {
                if (!into.TryGetValue(pair.Key, out var set))
                {
                    into[pair.Key] = new HashSet<Origin>(pair.Value);
                    changed = true;
                }
                else
                {
                    var before = set.Count;
                    set.UnionWith(pair.Value);
                    if (set.Count != before)
                        changed = true;
                }
            }
            return changed;
        }

        private static void ApplyStore(DecoratePlan plan, List<Instruction> instructions, int i,
            MethodDefinition decorate, Dictionary<VariableDefinition, HashSet<Origin>> state)
        {
            var dest = StoredVariable(instructions[i], decorate);
            if (dest == null || dest.VariableType.FullName != ArgumentContextTypeName)
                return;
            var origins = new HashSet<Origin>();
            var prev = i > 0 ? instructions[i - 1] : null;
            if (prev != null && plan.ByCall.TryGetValue(prev, out var producer))
            {
                if (producer.Kind == PlaceholderKind.ListItem)
                    origins.Add(producer.ArgIndex >= 0
                        ? new Origin { Kind = OriginKind.Constant, Index = producer.ArgIndex }
                        : new Origin { Kind = OriginKind.Variable });
                else if (producer.Kind == PlaceholderKind.EnumeratorCurrent)
                    origins.Add(new Origin { Kind = OriginKind.Variable });
                else
                    origins.Add(new Origin { Kind = OriginKind.Unknown });
            }
            else if (prev != null && IsArgLoad(prev, decorate))
            {
                var source = LoadedVariable(prev, decorate);
                if (source != null && state.TryGetValue(source, out var sourceOrigins))
                    origins.UnionWith(sourceOrigins);
                else
                    origins.Add(new Origin { Kind = OriginKind.Unknown });
            }
            else
            {
                origins.Add(new Origin { Kind = OriginKind.Unknown });
            }
            state[dest] = origins;
        }

        // Fail closed: every placeholder value must be consumed directly in
        // the Decorate body. Anything else (helper calls, fields, returns,
        // default values, construction) is a weave error, never silently
        // transplanted.
        private static void ValidatePlaceholderUses(DecoratePlan plan, List<Instruction> instructions,
            MethodDefinition decorate, TypeDefinition attributeDef)
        {
            for (var i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                var next = i + 1 < instructions.Count ? instructions[i + 1] : null;
                var prev = i > 0 ? instructions[i - 1] : null;

                if (ins.OpCode == OpCodes.Starg || ins.OpCode == OpCodes.Starg_S)
                {
                    if (ins.Operand is ParameterDefinition pd)
                    {
                        if (pd == decorate.Body.ThisParameter)
                            throw new InvalidOperationException(
                                attributeDef.FullName + ".Decorate assigns to 'this', which " +
                                "cannot be inlined.");
                        if (IsPlaceholderType(pd.ParameterType))
                            throw EscapeError(attributeDef, "assigns to the context parameter");
                    }
                    continue;
                }
                if (ins.OpCode == OpCodes.Newobj && ins.Operand is MethodReference ctor &&
                    IsPlaceholderType(ctor.DeclaringType))
                    throw EscapeError(attributeDef,
                        "constructs a " + ctor.DeclaringType.Name + " placeholder");
                if (ins.OpCode == OpCodes.Initobj && ins.Operand is TypeReference initType &&
                    IsPlaceholderType(initType))
                    throw EscapeError(attributeDef,
                        "uses default(" + initType.Name + ")");

                if (IsPlaceholderLoad(ins, decorate))
                {
                    if (plan.ByReceiver.ContainsKey(ins))
                        continue;
                    // Copy to another placeholder local of the same type.
                    var sourceType = PlaceholderLoadType(ins, decorate);
                    var dest = next != null ? StoredVariable(next, decorate) : null;
                    if (dest != null && dest.VariableType.FullName == sourceType)
                        continue;
                    throw EscapeError(attributeDef,
                        "passes a placeholder to another method or otherwise lets it escape");
                }

                var stored = StoredVariable(ins, decorate);
                if (stored != null && IsPlaceholderType(stored.VariableType))
                {
                    if (prev != null && plan.ByCall.TryGetValue(prev, out var producer) &&
                        ProducerMatches(producer.Kind, stored.VariableType.FullName))
                        continue;
                    if (prev != null && IsPlaceholderLoad(prev, decorate) &&
                        PlaceholderLoadType(prev, decorate) == stored.VariableType.FullName)
                        continue;
                    throw EscapeError(attributeDef,
                        "assigns a " + stored.VariableType.Name +
                        " from a shape the weaver cannot track");
                }

                if (plan.ByCall.TryGetValue(ins, out var placeholder) &&
                    IsProducerKind(placeholder.Kind))
                {
                    if (placeholder.Kind == PlaceholderKind.Args &&
                        plan.ListReceiverCalls.Contains(ins))
                        continue;
                    if (next != null && next.OpCode == OpCodes.Pop)
                    {
                        // get_Args leaves nothing on the stack after
                        // replacement, so its pop must disappear too. The
                        // other producers leave an index int for the pop.
                        if (placeholder.Kind == PlaceholderKind.Args)
                            plan.Removed.Add(next);
                        continue;
                    }
                    var dest = next != null ? StoredVariable(next, decorate) : null;
                    if (dest != null && ProducerMatches(placeholder.Kind, dest.VariableType.FullName))
                        continue;
                    throw EscapeError(attributeDef,
                        "lets a placeholder value escape instead of using it directly");
                }
            }
        }

        private static bool IsProducerKind(PlaceholderKind kind)
        {
            return kind == PlaceholderKind.Args ||
                   kind == PlaceholderKind.ListItem ||
                   kind == PlaceholderKind.GetEnumerator ||
                   kind == PlaceholderKind.EnumeratorCurrent;
        }

        private static bool ProducerMatches(PlaceholderKind kind, string destTypeName)
        {
            switch (kind)
            {
                case PlaceholderKind.Args:
                    return destTypeName == ArgumentListTypeName;
                case PlaceholderKind.ListItem:
                case PlaceholderKind.EnumeratorCurrent:
                    return destTypeName == ArgumentContextTypeName;
                case PlaceholderKind.GetEnumerator:
                    return destTypeName == EnumeratorTypeName;
                default:
                    return false;
            }
        }

        private static InvalidOperationException EscapeError(TypeDefinition attributeDef, string what)
        {
            return new InvalidOperationException(
                "the placeholder context in " + attributeDef.FullName + ".Decorate " + what +
                ". InvocationContext, ArgumentList and ArgumentContext are compile-time " +
                "placeholders: every use must appear directly in the Decorate body so " +
                "it can be replaced at weave time.");
        }

        private void ValidateAccessibility(DecoratePlan plan, List<Instruction> instructions,
            TypeDefinition attributeDef)
        {
            foreach (var ins in instructions)
            {
                if (plan.ByCall.ContainsKey(ins))
                    continue;
                switch (ins.Operand)
                {
                    case MethodReference method:
                        CheckAccessible(method.Resolve(), attributeDef);
                        break;
                    case FieldReference field:
                        CheckAccessible(field.Resolve(), attributeDef);
                        break;
                    case TypeReference type:
                        CheckAccessible(type.Resolve(), attributeDef);
                        break;
                }
            }
            foreach (var variable in plan.Definition.Body.Variables)
                CheckAccessible(variable.VariableType.Resolve(), attributeDef);
            foreach (var handler in plan.Definition.Body.ExceptionHandlers)
                if (handler.CatchType != null)
                    CheckAccessible(handler.CatchType.Resolve(), attributeDef);
        }

        private void CheckAccessible(MethodDefinition def, TypeDefinition attributeDef)
        {
            if (def == null || def.Module == _module || def.IsPublic)
                return;
            if (def.IsPrivate || def.IsFamily || def.IsFamilyAndAssembly)
                throw Inaccessible(attributeDef, def.FullName);
            if ((def.IsAssembly || def.IsFamilyOrAssembly) && !HasInternalsVisibleTo(def.Module))
                throw Inaccessible(attributeDef, def.FullName);
        }

        private void CheckAccessible(FieldDefinition def, TypeDefinition attributeDef)
        {
            if (def == null || def.Module == _module || def.IsPublic)
                return;
            if (def.IsPrivate || def.IsFamily || def.IsFamilyAndAssembly)
                throw Inaccessible(attributeDef, def.FullName);
            if ((def.IsAssembly || def.IsFamilyOrAssembly) && !HasInternalsVisibleTo(def.Module))
                throw Inaccessible(attributeDef, def.FullName);
        }

        private void CheckAccessible(TypeDefinition def, TypeDefinition attributeDef)
        {
            if (def == null || def.Module == _module)
                return;
            for (var t = def; t != null; t = t.DeclaringType)
            {
                if (t.IsPublic || t.IsNestedPublic)
                    continue;
                if (t.IsNestedPrivate || t.IsNestedFamily || t.IsNestedFamilyAndAssembly)
                    throw Inaccessible(attributeDef, def.FullName);
                if ((t.IsNestedAssembly || t.IsNestedFamilyOrAssembly || !t.IsNested) &&
                    !HasInternalsVisibleTo(def.Module))
                    throw Inaccessible(attributeDef, def.FullName);
            }
        }

        private static InvalidOperationException Inaccessible(TypeDefinition attributeDef, string member)
        {
            return new InvalidOperationException(
                attributeDef.FullName + ".Decorate is inlined into the decorated " +
                "method, so it cannot access the non-public member " + member +
                " from another assembly. Make the member public, or define the " +
                "decorator in the same assembly as the decorated method.");
        }

        private bool HasInternalsVisibleTo(ModuleDefinition module)
        {
            var assembly = module.Assembly;
            if (assembly == null)
                return false;
            foreach (var attribute in assembly.CustomAttributes)
            {
                if (attribute.AttributeType.FullName !=
                    "System.Runtime.CompilerServices.InternalsVisibleToAttribute")
                    continue;
                if (attribute.ConstructorArguments.Count == 0)
                    continue;
                var value = attribute.ConstructorArguments[0].Value as string;
                if (value == null)
                    continue;
                var name = value.Split(',')[0].Trim();
                if (name == _module.Assembly.Name.Name)
                    return true;
            }
            return false;
        }

        // ------------------------------------------------------------------
        // Placeholder recognition and IL stack accounting
        // ------------------------------------------------------------------

        private static bool TryGetPlaceholder(Instruction ins, out PlaceholderKind kind,
            out TypeReference valueType, out TypeReference firstParamType)
        {
            kind = PlaceholderKind.Proceed;
            valueType = null;
            firstParamType = null;
            if (ins.OpCode != OpCodes.Call && ins.OpCode != OpCodes.Callvirt)
                return false;
            if (!(ins.Operand is MethodReference method))
                return false;
            var declaring = method.DeclaringType.FullName;
            if (!IsPlaceholderTypeName(declaring))
                return false;

            var element = method is GenericInstanceMethod gim ? gim.ElementMethod : method;
            if (method is GenericInstanceMethod generic && generic.GenericArguments.Count > 0)
                valueType = generic.GenericArguments[0];
            if (element.Parameters.Count > 0)
                firstParamType = element.Parameters[0].ParameterType;

            switch (declaring + "." + element.Name)
            {
                case InvocationContextTypeName + ".Proceed":
                    kind = PlaceholderKind.Proceed; return true;
                case InvocationContextTypeName + ".get_Args":
                    kind = PlaceholderKind.Args; return true;
                case InvocationContextTypeName + ".GetResult":
                    kind = PlaceholderKind.GetResult; return true;
                case InvocationContextTypeName + ".SetResult":
                    kind = PlaceholderKind.SetResult; return true;
                case InvocationContextTypeName + ".get_MethodName":
                    kind = PlaceholderKind.MethodName; return true;
                case InvocationContextTypeName + ".get_DeclaringTypeName":
                    kind = PlaceholderKind.DeclaringTypeName; return true;
                case InvocationContextTypeName + ".get_MethodFullName":
                    kind = PlaceholderKind.MethodFullName; return true;
                case ArgumentListTypeName + ".get_Count":
                    kind = PlaceholderKind.ListCount; return true;
                case ArgumentListTypeName + ".get_Item":
                    kind = PlaceholderKind.ListItem; return true;
                case ArgumentListTypeName + ".GetEnumerator":
                    kind = PlaceholderKind.GetEnumerator; return true;
                case EnumeratorTypeName + ".get_Current":
                    kind = PlaceholderKind.EnumeratorCurrent; return true;
                case EnumeratorTypeName + ".MoveNext":
                    kind = PlaceholderKind.EnumeratorMoveNext; return true;
                case ArgumentContextTypeName + ".get_Index":
                    kind = PlaceholderKind.ArgIndex; return true;
                case ArgumentContextTypeName + ".get_Name":
                    kind = PlaceholderKind.ArgName; return true;
                case ArgumentContextTypeName + ".get_Type":
                    kind = PlaceholderKind.ArgType; return true;
                case ArgumentContextTypeName + ".get_TypeName":
                    kind = PlaceholderKind.ArgTypeName; return true;
                case ArgumentContextTypeName + ".Get":
                    kind = PlaceholderKind.ArgGet; return true;
                case ArgumentContextTypeName + ".Set":
                    kind = PlaceholderKind.ArgSet; return true;
                default:
                    throw new InvalidOperationException(
                        "unsupported placeholder member " + declaring + "." + element.Name +
                        ". Arguments are accessed through ctx.Args[...] / foreach " +
                        "(var arg in ctx.Args), the result through GetResult/SetResult.");
            }
        }

        private static bool IsPlaceholderTypeName(string fullName)
        {
            return fullName == InvocationContextTypeName ||
                   fullName == ArgumentListTypeName ||
                   fullName == ArgumentContextTypeName ||
                   fullName == EnumeratorTypeName;
        }

        private static bool IsPlaceholderType(TypeReference type)
        {
            return type != null && IsPlaceholderTypeName(type.FullName);
        }

        private static bool IsContextType(TypeReference type)
        {
            return type != null && type.FullName == InvocationContextTypeName;
        }

        private static VariableDefinition LoadedVariable(Instruction ins, MethodDefinition decorate)
        {
            if (ins.Operand is VariableDefinition variable &&
                (ins.OpCode == OpCodes.Ldloc || ins.OpCode == OpCodes.Ldloc_S ||
                 ins.OpCode == OpCodes.Ldloca || ins.OpCode == OpCodes.Ldloca_S))
                return variable;
            switch (ins.OpCode.Code)
            {
                case Code.Ldloc_0: return decorate.Body.Variables[0];
                case Code.Ldloc_1: return decorate.Body.Variables[1];
                case Code.Ldloc_2: return decorate.Body.Variables[2];
                case Code.Ldloc_3: return decorate.Body.Variables[3];
                default: return null;
            }
        }

        private static VariableDefinition StoredVariable(Instruction ins, MethodDefinition decorate)
        {
            if (ins.Operand is VariableDefinition variable &&
                (ins.OpCode == OpCodes.Stloc || ins.OpCode == OpCodes.Stloc_S))
                return variable;
            switch (ins.OpCode.Code)
            {
                case Code.Stloc_0: return decorate.Body.Variables[0];
                case Code.Stloc_1: return decorate.Body.Variables[1];
                case Code.Stloc_2: return decorate.Body.Variables[2];
                case Code.Stloc_3: return decorate.Body.Variables[3];
                default: return null;
            }
        }

        private static bool IsLoadOfType(Instruction ins, MethodDefinition decorate, string typeName)
        {
            var variable = LoadedVariable(ins, decorate);
            return variable != null && variable.VariableType.FullName == typeName;
        }

        private static bool IsListLoad(Instruction ins, MethodDefinition decorate)
        {
            return IsLoadOfType(ins, decorate, ArgumentListTypeName);
        }

        private static bool IsArgLoad(Instruction ins, MethodDefinition decorate)
        {
            return IsLoadOfType(ins, decorate, ArgumentContextTypeName);
        }

        private static bool IsEnumeratorLoad(Instruction ins, MethodDefinition decorate)
        {
            return IsLoadOfType(ins, decorate, EnumeratorTypeName);
        }

        private static bool IsContextLoad(Instruction ins, MethodDefinition decorate)
        {
            if (IsLoadOfType(ins, decorate, InvocationContextTypeName))
                return true;
            if (ins.Operand is ParameterDefinition parameter &&
                (ins.OpCode == OpCodes.Ldarg || ins.OpCode == OpCodes.Ldarg_S ||
                 ins.OpCode == OpCodes.Ldarga || ins.OpCode == OpCodes.Ldarga_S))
                return IsContextType(parameter.ParameterType);
            // Slot 1 is the context parameter (slot 0 is 'this').
            return ins.OpCode == OpCodes.Ldarg_1;
        }

        private static bool IsPlaceholderLoad(Instruction ins, MethodDefinition decorate)
        {
            return PlaceholderLoadType(ins, decorate) != null;
        }

        private static string PlaceholderLoadType(Instruction ins, MethodDefinition decorate)
        {
            var variable = LoadedVariable(ins, decorate);
            if (variable != null && IsPlaceholderType(variable.VariableType))
                return variable.VariableType.FullName;
            if (IsContextLoad(ins, decorate))
                return InvocationContextTypeName;
            return null;
        }

        private static bool IsPlaceholderStore(Instruction ins, MethodDefinition decorate)
        {
            var variable = StoredVariable(ins, decorate);
            return variable != null && IsPlaceholderType(variable.VariableType);
        }

        private static bool TryGetIntConstant(Instruction ins, out int value)
        {
            switch (ins.OpCode.Code)
            {
                case Code.Ldc_I4_M1: value = -1; return true;
                case Code.Ldc_I4_0: value = 0; return true;
                case Code.Ldc_I4_1: value = 1; return true;
                case Code.Ldc_I4_2: value = 2; return true;
                case Code.Ldc_I4_3: value = 3; return true;
                case Code.Ldc_I4_4: value = 4; return true;
                case Code.Ldc_I4_5: value = 5; return true;
                case Code.Ldc_I4_6: value = 6; return true;
                case Code.Ldc_I4_7: value = 7; return true;
                case Code.Ldc_I4_8: value = 8; return true;
                case Code.Ldc_I4_S: value = (sbyte)ins.Operand; return true;
                case Code.Ldc_I4: value = (int)ins.Operand; return true;
                default: value = 0; return false;
            }
        }

        private static int FindExpressionStart(List<Instruction> instructions, int callIndex, int consumed)
        {
            var balance = consumed;
            for (var i = callIndex - 1; i >= 0; i--)
            {
                balance += StackPopCount(instructions[i]) - StackPushCount(instructions[i]);
                if (balance == 0)
                    return i;
                if (balance < 0)
                    return -1;
            }
            return -1;
        }

        private static bool TryFindExpressionEnd(List<Instruction> instructions, int start,
            int baseHeight, out int end)
        {
            end = start;
            var height = baseHeight;
            for (var i = start; i < instructions.Count; i++)
            {
                var flow = instructions[i].OpCode.FlowControl;
                if (flow == FlowControl.Branch || flow == FlowControl.Cond_Branch)
                    return false;
                height += StackPushCount(instructions[i]) - StackPopCount(instructions[i]);
                if (height == baseHeight + 1)
                {
                    end = i + 1;
                    return true;
                }
                if (height <= baseHeight)
                    return false;
            }
            return false;
        }

        private static int StackPopCount(Instruction ins)
        {
            switch (ins.OpCode.StackBehaviourPop)
            {
                case StackBehaviour.Pop0: return 0;
                case StackBehaviour.Pop1:
                case StackBehaviour.Popi:
                case StackBehaviour.Popref: return 1;
                case StackBehaviour.Pop1_pop1:
                case StackBehaviour.Popi_pop1:
                case StackBehaviour.Popi_popi:
                case StackBehaviour.Popi_popi8:
                case StackBehaviour.Popi_popr4:
                case StackBehaviour.Popi_popr8:
                case StackBehaviour.Popref_pop1:
                case StackBehaviour.Popref_popi: return 2;
                case StackBehaviour.Popref_popi_popi:
                case StackBehaviour.Popref_popi_popr8:
                case StackBehaviour.Popref_popi_popr4:
                case StackBehaviour.Popref_popi_popi8: return 3;
                case StackBehaviour.Varpop:
                    if (ins.Operand is MethodReference method)
                    {
                        var element = method is GenericInstanceMethod gim ? gim.ElementMethod : method;
                        var count = element.Parameters.Count;
                        if (ins.OpCode != OpCodes.Newobj && element.HasThis)
                            count++;
                        return count;
                    }
                    if (ins.Operand is CallSite callSite)
                        return callSite.Parameters.Count + (callSite.HasThis ? 1 : 0);
                    return 0;
                default: return 0;
            }
        }

        private static int StackPushCount(Instruction ins)
        {
            switch (ins.OpCode.StackBehaviourPush)
            {
                case StackBehaviour.Push0: return 0;
                case StackBehaviour.Push1:
                case StackBehaviour.Pushi:
                case StackBehaviour.Pushi8:
                case StackBehaviour.Pushr4:
                case StackBehaviour.Pushr8:
                case StackBehaviour.Pushref: return 1;
                case StackBehaviour.Push1_push1: return 2;
                case StackBehaviour.Varpush:
                    if (ins.OpCode == OpCodes.Newobj)
                        return 1;
                    if (ins.Operand is MethodReference method)
                    {
                        var element = method is GenericInstanceMethod gim ? gim.ElementMethod : method;
                        return element.ReturnType.FullName == "System.Void" ? 0 : 1;
                    }
                    if (ins.Operand is CallSite callSite)
                        return callSite.ReturnType.FullName == "System.Void" ? 0 : 1;
                    return 0;
                default: return 0;
            }
        }

        // ------------------------------------------------------------------
        // Type compatibility between context accesses and the real signature
        // ------------------------------------------------------------------

        private static bool CanRead(TypeReference from, TypeReference to)
        {
            if (from.FullName == to.FullName)
                return true;
            if (to.FullName == "System.Object")
                return true;
            if (IsEnumUnderlyingPair(from, to))
                return true;
            if (from.IsValueType && to.IsValueType)
                return false;
            if (from.IsValueType)
                // Boxing to a base class or implemented interface.
                return IsAssignableTo(from, to);
            if (to.IsValueType)
            {
                // Unboxing: only from object or an interface the value
                // type implements. Reading a string argument as int is a
                // weave-time error, not a runtime cast failure.
                if (from.FullName == "System.Object")
                    return true;
                var def = SafeResolve(from);
                return def != null && def.IsInterface && IsAssignableTo(to, from);
            }
            // Reference types: an upcast needs no conversion, a downcast
            // becomes castclass.
            return true;
        }

        private static bool CanWrite(TypeReference valueType, TypeReference targetType)
        {
            if (valueType.FullName == targetType.FullName)
                return true;
            if (targetType.FullName == "System.Object")
                return true;
            if (IsEnumUnderlyingPair(valueType, targetType))
                return true;
            if (valueType.IsValueType && targetType.IsValueType)
                return false;
            if (valueType.IsValueType)
                return IsAssignableTo(valueType, targetType);
            if (targetType.IsValueType)
            {
                if (valueType.FullName == "System.Object")
                    return true;
                var def = SafeResolve(valueType);
                return def != null && def.IsInterface &&
                       IsAssignableTo(targetType, valueType);
            }
            return IsAssignableTo(valueType, targetType);
        }

        private static TypeDefinition SafeResolve(TypeReference type)
        {
            try
            {
                return type.Resolve();
            }
            catch
            {
                return null;
            }
        }

        private static bool IsEnumUnderlyingPair(TypeReference a, TypeReference b)
        {
            return EnumUnderlyingName(a) == b.FullName || EnumUnderlyingName(b) == a.FullName;
        }

        private static string EnumUnderlyingName(TypeReference type)
        {
            try
            {
                var def = type.Resolve();
                if (def == null || !def.IsEnum)
                    return null;
                var field = def.Fields.FirstOrDefault(f => f.Name == "value__");
                return field != null ? field.FieldType.FullName : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool IsAssignableTo(TypeReference from, TypeReference to)
        {
            if (from.FullName == to.FullName)
                return true;
            if (to.FullName == "System.Object")
                return true;
            if (from is ArrayType fromArray && to is ArrayType toArray)
                return fromArray.Rank == toArray.Rank &&
                       IsAssignableTo(fromArray.ElementType, toArray.ElementType);
            TypeDefinition def;
            try
            {
                def = from.Resolve();
            }
            catch
            {
                return false;
            }
            if (def == null)
                return false;
            foreach (var iface in def.Interfaces)
                if (iface.InterfaceType.FullName == to.FullName ||
                    IsAssignableTo(iface.InterfaceType, to))
                    return true;
            if (def.BaseType != null)
                return IsAssignableTo(def.BaseType, to);
            return false;
        }

        private void EmitConvert(List<Instruction> sink, TypeReference from, TypeReference to)
        {
            if (from.FullName == to.FullName)
                return;
            if (to.FullName == "System.Object")
            {
                if (from.IsValueType)
                    sink.Add(Instruction.Create(OpCodes.Box, _module.ImportReference(from)));
                return;
            }
            if (from.FullName == "System.Object")
            {
                sink.Add(to.IsValueType
                    ? Instruction.Create(OpCodes.Unbox_Any, _module.ImportReference(to))
                    : Instruction.Create(OpCodes.Castclass, _module.ImportReference(to)));
                return;
            }
            if (from.IsValueType && to.IsValueType)
                return; // enum <-> underlying integral: same stack type
            if (from.IsValueType)
            {
                sink.Add(Instruction.Create(OpCodes.Box, _module.ImportReference(from)));
                if (!IsAssignableTo(from, to))
                    sink.Add(Instruction.Create(OpCodes.Castclass, _module.ImportReference(to)));
                return;
            }
            if (!IsAssignableTo(from, to))
                sink.Add(Instruction.Create(OpCodes.Castclass, _module.ImportReference(to)));
        }

        // ------------------------------------------------------------------
        // Wrapper emission: transplant the Decorate body into the shell
        // ------------------------------------------------------------------

        private FieldDefinition CreateAttributeField(TypeDefinition declaringType,
            MethodDefinition method, TypeDefinition attributeDef, int index)
        {
            PromoteType(attributeDef);
            var field = new FieldDefinition(
                "__decorator_" + Sanitize(method.Name) + "_" + index + "_" +
                Sanitize(attributeDef.Name) + "_" + _counter++,
                FieldAttributes.Private | FieldAttributes.Static,
                _module.ImportReference(attributeDef));
            declaringType.Fields.Add(field);
            return field;
        }

        private void EmitWrapper(MethodDefinition shell, MethodDefinition proceedTarget,
            DecoratePlan plan, FieldDefinition attributeField,
            CustomAttribute attribute, TypeDefinition attributeDef, MethodDefinition original)
        {
            var decorate = plan.Definition;
            var body = new MethodBody(shell);
            shell.Body = body;
            body.InitLocals = true;
            body.MaxStackSize = decorate.Body.MaxStackSize + shell.Parameters.Count + 16;

            var attributeLocal = new VariableDefinition(_module.ImportReference(attributeDef));
            body.Variables.Add(attributeLocal);
            VariableDefinition resultLocal = null;
            if (shell.ReturnType.FullName != "System.Void")
            {
                resultLocal = new VariableDefinition(shell.ReturnType);
                body.Variables.Add(resultLocal);
            }
            var localMap = new Dictionary<VariableDefinition, VariableDefinition>();
            // Placeholder locals are not materialized. An ArgumentContext
            // or enumerator local becomes a hidden int local holding the
            // argument index it currently refers to.
            var hiddenIndexLocals = new Dictionary<VariableDefinition, VariableDefinition>();
            foreach (var variable in decorate.Body.Variables)
            {
                if (IsPlaceholderType(variable.VariableType))
                {
                    if (variable.VariableType.FullName == ArgumentContextTypeName ||
                        variable.VariableType.FullName == EnumeratorTypeName)
                    {
                        var hidden = new VariableDefinition(_module.TypeSystem.Int32);
                        body.Variables.Add(hidden);
                        hiddenIndexLocals[variable] = hidden;
                    }
                    continue;
                }
                PromoteType(variable.VariableType.Resolve());
                var mapped = new VariableDefinition(_module.ImportReference(variable.VariableType));
                body.Variables.Add(mapped);
                localMap[variable] = mapped;
            }
            var tempLocals = new Dictionary<string, VariableDefinition>();

            var il = body.GetILProcessor();
            EmitLoadAttribute(il, attributeField, attribute, attributeDef);
            il.Emit(OpCodes.Stloc, attributeLocal);

            var epilogue = Instruction.Create(OpCodes.Nop);
            var emitted = new List<Instruction>();
            var firstMap = new Dictionary<Instruction, Instruction>();
            var pending = new List<Instruction>();

            void EmitFor(Instruction source, List<Instruction> replacements)
            {
                foreach (var replacement in replacements)
                    emitted.Add(replacement);
                firstMap[source] = replacements[0];
                foreach (var removed in pending)
                    firstMap[removed] = replacements[0];
                pending.Clear();
            }

            var instructions = decorate.Body.Instructions.ToList();
            for (var i = 0; i < instructions.Count; i++)
            {
                var ins = instructions[i];
                if (plan.Removed.Contains(ins))
                {
                    pending.Add(ins);
                    continue;
                }
                if (plan.ByCall.TryGetValue(ins, out var placeholder))
                {
                    EmitFor(ins, BuildPlaceholder(placeholder, shell, proceedTarget,
                        original, resultLocal, body, tempLocals, hiddenIndexLocals));
                    continue;
                }
                var storedPlaceholder = StoredVariable(ins, decorate);
                if (storedPlaceholder != null && IsPlaceholderType(storedPlaceholder.VariableType))
                {
                    // The producer/copy before this store left the argument
                    // index on the stack (or nothing for list/context).
                    EmitFor(ins, hiddenIndexLocals.TryGetValue(storedPlaceholder, out var hidden)
                        ? new List<Instruction> { Instruction.Create(OpCodes.Stloc, hidden) }
                        : new List<Instruction> { Instruction.Create(OpCodes.Nop) });
                    continue;
                }
                if (IsPlaceholderLoad(ins, decorate))
                {
                    // Copy of a placeholder local (receiver loads were
                    // removed during planning): copy the hidden index.
                    var source = LoadedVariable(ins, decorate);
                    EmitFor(ins, source != null &&
                                 hiddenIndexLocals.TryGetValue(source, out var hiddenSource)
                        ? new List<Instruction> { Instruction.Create(OpCodes.Ldloc, hiddenSource) }
                        : new List<Instruction> { Instruction.Create(OpCodes.Nop) });
                    continue;
                }
                EmitFor(ins, new List<Instruction>
                {
                    CloneForTransplant(ins, decorate, localMap, attributeLocal, epilogue),
                });
            }
            foreach (var removed in pending)
                firstMap[removed] = epilogue;
            pending.Clear();

            // Resolve branch targets, which were cloned as references to
            // the original Decorate instructions.
            foreach (var ins in emitted)
            {
                if (ins.Operand is Instruction target && firstMap.TryGetValue(target, out var mapped))
                    ins.Operand = mapped;
                else if (ins.Operand is Instruction[] targets)
                    ins.Operand = targets
                        .Select(t => firstMap.TryGetValue(t, out var m) ? m : t)
                        .ToArray();
            }

            foreach (var ins in emitted)
                il.Append(ins);
            il.Append(epilogue);
            if (resultLocal != null)
                il.Emit(OpCodes.Ldloc, resultLocal);
            il.Emit(OpCodes.Ret);

            foreach (var handler in decorate.Body.ExceptionHandlers)
            {
                PromoteType(handler.CatchType != null ? handler.CatchType.Resolve() : null);
                body.ExceptionHandlers.Add(new ExceptionHandler(handler.HandlerType)
                {
                    TryStart = MapTransplanted(handler.TryStart, firstMap, epilogue),
                    TryEnd = MapTransplanted(handler.TryEnd, firstMap, epilogue),
                    HandlerStart = MapTransplanted(handler.HandlerStart, firstMap, epilogue),
                    HandlerEnd = MapTransplanted(handler.HandlerEnd, firstMap, epilogue),
                    FilterStart = MapTransplanted(handler.FilterStart, firstMap, epilogue),
                    CatchType = handler.CatchType != null
                        ? _module.ImportReference(handler.CatchType)
                        : null,
                });
            }
        }

        private static Instruction MapTransplanted(Instruction ins,
            Dictionary<Instruction, Instruction> map, Instruction epilogue)
        {
            if (ins == null)
                return null;
            return map.TryGetValue(ins, out var mapped) ? mapped : epilogue;
        }

        private Instruction CloneForTransplant(Instruction ins, MethodDefinition decorate,
            Dictionary<VariableDefinition, VariableDefinition> localMap,
            VariableDefinition attributeLocal, Instruction epilogue)
        {
            if (ins.OpCode == OpCodes.Ret)
                return Instruction.Create(OpCodes.Br, epilogue);

            var variable = LoadedVariable(ins, decorate);
            if (variable != null && IsPlaceholderType(variable.VariableType))
                throw new InvalidOperationException(
                    "internal error: placeholder local reached transplant cloning.");
            if (variable != null)
            {
                var opcode = ins.OpCode == OpCodes.Ldloca || ins.OpCode == OpCodes.Ldloca_S
                    ? OpCodes.Ldloca
                    : OpCodes.Ldloc;
                return Instruction.Create(opcode, localMap[variable]);
            }
            if (ins.Operand is VariableDefinition stored &&
                (ins.OpCode == OpCodes.Stloc || ins.OpCode == OpCodes.Stloc_S))
                return Instruction.Create(OpCodes.Stloc, localMap[stored]);
            switch (ins.OpCode.Code)
            {
                case Code.Stloc_0: return Instruction.Create(OpCodes.Stloc, localMap[decorate.Body.Variables[0]]);
                case Code.Stloc_1: return Instruction.Create(OpCodes.Stloc, localMap[decorate.Body.Variables[1]]);
                case Code.Stloc_2: return Instruction.Create(OpCodes.Stloc, localMap[decorate.Body.Variables[2]]);
                case Code.Stloc_3: return Instruction.Create(OpCodes.Stloc, localMap[decorate.Body.Variables[3]]);
            }

            // 'this' in Decorate is the attribute instance.
            if (ins.OpCode == OpCodes.Ldarg_0 ||
                (ins.Operand is ParameterDefinition p1 && p1 == decorate.Body.ThisParameter &&
                 (ins.OpCode == OpCodes.Ldarg || ins.OpCode == OpCodes.Ldarg_S)))
                return Instruction.Create(OpCodes.Ldloc, attributeLocal);
            if (ins.Operand is ParameterDefinition p2 && p2 == decorate.Body.ThisParameter &&
                (ins.OpCode == OpCodes.Ldarga || ins.OpCode == OpCodes.Ldarga_S))
                return Instruction.Create(OpCodes.Ldloca, attributeLocal);

            // Placeholder expansion can push branch targets out of the
            // short-branch range, so widen every short branch.
            var widened = WidenBranch(ins);
            if (widened != null)
                return widened;
            var clone = CreateShellInstruction(ins);
            switch (ins.Operand)
            {
                case MethodReference method:
                    PromoteMethod(method.Resolve());
                    clone.Operand = _module.ImportReference(method);
                    break;
                case FieldReference field:
                    PromoteField(field.Resolve());
                    clone.Operand = _module.ImportReference(field);
                    break;
                case TypeReference type:
                    PromoteType(type.Resolve());
                    clone.Operand = _module.ImportReference(type);
                    break;
                case CallSite _:
                    // calli sites are module-scoped; the clone already
                    // carries the original operand.
                    break;
                // Branch targets and constants are handled by the caller /
                // CreateShellInstruction.
            }
            return clone;
        }

        private static Instruction WidenBranch(Instruction ins)
        {
            if (!(ins.Operand is Instruction target))
                return null;
            switch (ins.OpCode.Code)
            {
                case Code.Br_S: return Instruction.Create(OpCodes.Br, target);
                case Code.Brfalse_S: return Instruction.Create(OpCodes.Brfalse, target);
                case Code.Brtrue_S: return Instruction.Create(OpCodes.Brtrue, target);
                case Code.Beq_S: return Instruction.Create(OpCodes.Beq, target);
                case Code.Bge_S: return Instruction.Create(OpCodes.Bge, target);
                case Code.Bgt_S: return Instruction.Create(OpCodes.Bgt, target);
                case Code.Ble_S: return Instruction.Create(OpCodes.Ble, target);
                case Code.Blt_S: return Instruction.Create(OpCodes.Blt, target);
                case Code.Bne_Un_S: return Instruction.Create(OpCodes.Bne_Un, target);
                case Code.Bge_Un_S: return Instruction.Create(OpCodes.Bge_Un, target);
                case Code.Bgt_Un_S: return Instruction.Create(OpCodes.Bgt_Un, target);
                case Code.Ble_Un_S: return Instruction.Create(OpCodes.Ble_Un, target);
                case Code.Blt_Un_S: return Instruction.Create(OpCodes.Blt_Un, target);
                case Code.Leave_S: return Instruction.Create(OpCodes.Leave, target);
                default: return null;
            }
        }

        // The transplanted body lives in the decorated method's class, so
        // non-public members of the decorator (same assembly) are widened
        // just enough to remain reachable. External non-public members were
        // rejected during planning.
        private void PromoteMethod(MethodDefinition def)
        {
            if (def == null || def.Module != _module || def.IsPublic || def.IsAssembly)
                return;
            def.Attributes = (def.Attributes & ~MethodAttributes.MemberAccessMask) |
                (def.IsVirtual ? MethodAttributes.Public : MethodAttributes.Assembly);
        }

        private void PromoteField(FieldDefinition def)
        {
            if (def == null || def.Module != _module || def.IsPublic || def.IsAssembly)
                return;
            def.Attributes = (def.Attributes & ~FieldAttributes.FieldAccessMask) |
                FieldAttributes.Assembly;
        }

        private void PromoteType(TypeDefinition def)
        {
            if (def == null || def.Module != _module)
                return;
            if (def.DeclaringType != null)
            {
                PromoteType(def.DeclaringType);
                if (!def.IsNestedPublic && !def.IsNestedAssembly)
                    def.Attributes = (def.Attributes & ~TypeAttributes.VisibilityMask) |
                        TypeAttributes.NestedAssembly;
            }
        }

        private List<Instruction> BuildPlaceholder(PlaceholderPlan placeholder,
            MethodDefinition shell, MethodDefinition proceedTarget, MethodDefinition original,
            VariableDefinition resultLocal, MethodBody body,
            Dictionary<string, VariableDefinition> tempLocals,
            Dictionary<VariableDefinition, VariableDefinition> hiddenIndexLocals)
        {
            var result = new List<Instruction>();
            var singleConstant = placeholder.Origins != null &&
                                 placeholder.Origins.Count == 1 &&
                                 placeholder.Origins.First().Kind == OriginKind.Constant
                ? placeholder.Origins.First().Index
                : -1;
            VariableDefinition hidden = null;
            if (placeholder.ReceiverLocal != null)
                hiddenIndexLocals.TryGetValue(placeholder.ReceiverLocal, out hidden);

            switch (placeholder.Kind)
            {
                case PlaceholderKind.Proceed:
                    if (!shell.IsStatic)
                        result.Add(Instruction.Create(OpCodes.Ldarg_0));
                    for (var i = 0; i < shell.Parameters.Count; i++)
                        result.Add(LdargInstruction(shell, i));
                    result.Add(Instruction.Create(OpCodes.Call, proceedTarget));
                    if (resultLocal != null)
                        result.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
                    break;

                case PlaceholderKind.MethodName:
                    result.Add(Instruction.Create(OpCodes.Ldstr, original.Name));
                    break;
                case PlaceholderKind.DeclaringTypeName:
                    result.Add(Instruction.Create(OpCodes.Ldstr, original.DeclaringType.FullName));
                    break;
                case PlaceholderKind.MethodFullName:
                    result.Add(Instruction.Create(OpCodes.Ldstr,
                        original.DeclaringType.FullName + "." + original.Name));
                    break;

                case PlaceholderKind.Args:
                    // Nothing is materialized; the following list member
                    // or store consumes the placeholder directly.
                    result.Add(Instruction.Create(OpCodes.Nop));
                    break;
                case PlaceholderKind.ListCount:
                    result.Add(Instruction.Create(OpCodes.Ldc_I4, shell.Parameters.Count));
                    break;
                case PlaceholderKind.ListItem:
                    // Leaves the argument index on the stack for the store
                    // into the ArgumentContext local's hidden index local.
                    // A name indexer bakes the resolved index; a numeric
                    // indexer keeps its index expression.
                    result.Add(placeholder.IsNameIndexer
                        ? Instruction.Create(OpCodes.Ldc_I4, placeholder.ArgIndex)
                        : Instruction.Create(OpCodes.Nop));
                    break;
                case PlaceholderKind.GetEnumerator:
                    result.Add(Instruction.Create(OpCodes.Ldc_I4_M1));
                    break;
                case PlaceholderKind.EnumeratorMoveNext:
                    result.Add(Instruction.Create(OpCodes.Ldloc, hidden));
                    result.Add(Instruction.Create(OpCodes.Ldc_I4_1));
                    result.Add(Instruction.Create(OpCodes.Add));
                    result.Add(Instruction.Create(OpCodes.Dup));
                    result.Add(Instruction.Create(OpCodes.Stloc, hidden));
                    result.Add(Instruction.Create(OpCodes.Ldc_I4, shell.Parameters.Count));
                    result.Add(Instruction.Create(OpCodes.Clt));
                    break;
                case PlaceholderKind.EnumeratorCurrent:
                    result.Add(Instruction.Create(OpCodes.Ldloc, hidden));
                    break;

                case PlaceholderKind.ArgIndex:
                    result.Add(singleConstant >= 0
                        ? Instruction.Create(OpCodes.Ldc_I4, singleConstant)
                        : Instruction.Create(OpCodes.Ldloc, hidden));
                    break;
                case PlaceholderKind.ArgName:
                    if (singleConstant >= 0)
                    {
                        result.Add(Instruction.Create(OpCodes.Ldstr,
                            shell.Parameters[singleConstant].Name));
                    }
                    else
                    {
                        result.Add(Instruction.Create(OpCodes.Ldloc, hidden));
                        BuildVariableStringSwitch(result, shell,
                            shell.Parameters.Select(p => p.Name).ToList());
                    }
                    break;
                case PlaceholderKind.ArgTypeName:
                    if (singleConstant >= 0)
                    {
                        result.Add(Instruction.Create(OpCodes.Ldstr,
                            shell.Parameters[singleConstant].ParameterType.FullName));
                    }
                    else
                    {
                        result.Add(Instruction.Create(OpCodes.Ldloc, hidden));
                        BuildVariableStringSwitch(result, shell,
                            shell.Parameters.Select(p => p.ParameterType.FullName).ToList());
                    }
                    break;
                case PlaceholderKind.ArgType:
                    if (singleConstant >= 0)
                    {
                        result.Add(Instruction.Create(OpCodes.Ldtoken,
                            _module.ImportReference(
                                shell.Parameters[singleConstant].ParameterType)));
                        result.Add(Instruction.Create(OpCodes.Call, GetTypeFromHandle()));
                    }
                    else
                    {
                        result.Add(Instruction.Create(OpCodes.Ldloc, hidden));
                        BuildVariableArgType(result, shell);
                    }
                    break;

                case PlaceholderKind.GetResult:
                    result.Add(Instruction.Create(OpCodes.Ldloc, resultLocal));
                    EmitConvert(result, shell.ReturnType, placeholder.ValueType);
                    break;
                case PlaceholderKind.SetResult:
                    EmitConvert(result, placeholder.ValueType, shell.ReturnType);
                    result.Add(Instruction.Create(OpCodes.Stloc, resultLocal));
                    break;

                case PlaceholderKind.ArgGet:
                    if (singleConstant >= 0)
                    {
                        result.Add(LdargInstruction(shell, singleConstant));
                        EmitConvert(result,
                            shell.Parameters[singleConstant].ParameterType,
                            placeholder.ValueType);
                    }
                    else
                    {
                        result.Add(Instruction.Create(OpCodes.Ldloc, hidden));
                        BuildVariableGetArg(result, placeholder, shell);
                    }
                    break;

                case PlaceholderKind.ArgSet:
                    if (singleConstant >= 0)
                    {
                        EmitConvert(result, placeholder.ValueType,
                            shell.Parameters[singleConstant].ParameterType);
                        result.Add(Instruction.Create(OpCodes.Starg,
                            shell.Parameters[singleConstant]));
                    }
                    else
                    {
                        BuildVariableSetArg(result, placeholder, shell, body,
                            tempLocals, hidden);
                    }
                    break;
            }
            if (result.Count == 0)
                result.Add(Instruction.Create(OpCodes.Nop));
            return result;
        }

        private MethodReference GetTypeFromHandle()
        {
            if (_getTypeFromHandle == null)
            {
                // Build the reference from metadata scoped to the target
                // module's core library. Importing it from the host
                // runtime's reflection types (typeof(Type).GetMethod(...))
                // would scope it to System.Private.CoreLib and poison
                // the woven assembly's references.
                var coreLibrary = _module.TypeSystem.CoreLibrary;
                var typeType = new TypeReference("System", "Type", _module, coreLibrary);
                var handleType = new TypeReference("System", "RuntimeTypeHandle", _module, coreLibrary)
                {
                    IsValueType = true,
                };
                var m = new MethodReference("GetTypeFromHandle", typeType, typeType);
                m.Parameters.Add(new ParameterDefinition(handleType));
                _getTypeFromHandle = m;
            }
            return _getTypeFromHandle;
        }

        private void BuildVariableGetArg(List<Instruction> result, PlaceholderPlan placeholder,
            MethodDefinition shell)
        {
            var end = Instruction.Create(OpCodes.Nop);
            var cases = new List<Instruction>();
            var bodies = new List<List<Instruction>>();
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                var paramType = shell.Parameters[i].ParameterType;
                var caseBody = new List<Instruction>();
                if (CanRead(paramType, placeholder.ValueType))
                {
                    caseBody.Add(LdargInstruction(shell, i));
                    EmitConvert(caseBody, paramType, placeholder.ValueType);
                    caseBody.Add(Instruction.Create(OpCodes.Br, end));
                }
                else
                {
                    caseBody.AddRange(ThrowSequence("System.InvalidCastException",
                        "argument " + i + " is " + paramType.FullName + ", not " +
                        placeholder.ValueType.FullName));
                }
                cases.Add(caseBody[0]);
                bodies.Add(caseBody);
            }
            result.Add(Instruction.Create(OpCodes.Switch, cases.ToArray()));
            result.AddRange(ThrowSequence("System.ArgumentOutOfRangeException",
                "argument index is out of range"));
            foreach (var caseBody in bodies)
                result.AddRange(caseBody);
            result.Add(end);
        }

        private void BuildVariableStringSwitch(List<Instruction> result, MethodDefinition shell,
            List<string> values)
        {
            var end = Instruction.Create(OpCodes.Nop);
            var cases = new List<Instruction>();
            var bodies = new List<List<Instruction>>();
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                var caseBody = new List<Instruction>
                {
                    Instruction.Create(OpCodes.Ldstr, values[i]),
                    Instruction.Create(OpCodes.Br, end),
                };
                cases.Add(caseBody[0]);
                bodies.Add(caseBody);
            }
            result.Add(Instruction.Create(OpCodes.Switch, cases.ToArray()));
            result.AddRange(ThrowSequence("System.ArgumentOutOfRangeException",
                "argument index is out of range"));
            foreach (var caseBody in bodies)
                result.AddRange(caseBody);
            result.Add(end);
        }

        private void BuildVariableArgType(List<Instruction> result, MethodDefinition shell)
        {
            var end = Instruction.Create(OpCodes.Nop);
            var cases = new List<Instruction>();
            var bodies = new List<List<Instruction>>();
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                var caseBody = new List<Instruction>
                {
                    Instruction.Create(OpCodes.Ldtoken,
                        _module.ImportReference(shell.Parameters[i].ParameterType)),
                    Instruction.Create(OpCodes.Call, GetTypeFromHandle()),
                    Instruction.Create(OpCodes.Br, end),
                };
                cases.Add(caseBody[0]);
                bodies.Add(caseBody);
            }
            result.Add(Instruction.Create(OpCodes.Switch, cases.ToArray()));
            result.AddRange(ThrowSequence("System.ArgumentOutOfRangeException",
                "argument index is out of range"));
            foreach (var caseBody in bodies)
                result.AddRange(caseBody);
            result.Add(end);
        }

        private void BuildVariableSetArg(List<Instruction> result, PlaceholderPlan placeholder,
            MethodDefinition shell, MethodBody body,
            Dictionary<string, VariableDefinition> tempLocals, VariableDefinition hiddenIndex)
        {
            if (!tempLocals.TryGetValue(placeholder.ValueType.FullName, out var temp))
            {
                temp = new VariableDefinition(_module.ImportReference(placeholder.ValueType));
                body.Variables.Add(temp);
                tempLocals[placeholder.ValueType.FullName] = temp;
            }
            // The stack holds [value]; park it, then switch on the hidden
            // argument index.
            result.Add(Instruction.Create(OpCodes.Stloc, temp));
            result.Add(Instruction.Create(OpCodes.Ldloc, hiddenIndex));
            var end = Instruction.Create(OpCodes.Nop);
            var cases = new List<Instruction>();
            var bodies = new List<List<Instruction>>();
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                var paramType = shell.Parameters[i].ParameterType;
                var caseBody = new List<Instruction>();
                if (CanWrite(placeholder.ValueType, paramType))
                {
                    caseBody.Add(Instruction.Create(OpCodes.Ldloc, temp));
                    EmitConvert(caseBody, placeholder.ValueType, paramType);
                    caseBody.Add(Instruction.Create(OpCodes.Starg, shell.Parameters[i]));
                    caseBody.Add(Instruction.Create(OpCodes.Br, end));
                }
                else
                {
                    caseBody.AddRange(ThrowSequence("System.InvalidCastException",
                        "argument " + i + " is " + paramType.FullName + ", not " +
                        placeholder.ValueType.FullName));
                }
                cases.Add(caseBody[0]);
                bodies.Add(caseBody);
            }
            result.Add(Instruction.Create(OpCodes.Switch, cases.ToArray()));
            result.AddRange(ThrowSequence("System.ArgumentOutOfRangeException",
                "argument index is out of range"));
            foreach (var caseBody in bodies)
                result.AddRange(caseBody);
            result.Add(end);
        }

        private List<Instruction> ThrowSequence(string exceptionTypeName, string message)
        {
            var dot = exceptionTypeName.LastIndexOf('.');
            var type = new TypeReference(
                exceptionTypeName.Substring(0, dot),
                exceptionTypeName.Substring(dot + 1),
                _module, _module.TypeSystem.CoreLibrary);
            var ctor = new MethodReference(".ctor", _module.TypeSystem.Void, type)
            {
                HasThis = true,
            };
            ctor.Parameters.Add(new ParameterDefinition(_module.TypeSystem.String));
            return new List<Instruction>
            {
                Instruction.Create(OpCodes.Ldstr, message),
                Instruction.Create(OpCodes.Newobj, ctor),
                Instruction.Create(OpCodes.Throw),
            };
        }

        private static Instruction LdargInstruction(MethodDefinition method, int paramIndex)
        {
            var slot = paramIndex + (method.IsStatic ? 0 : 1);
            switch (slot)
            {
                case 0: return Instruction.Create(OpCodes.Ldarg_0);
                case 1: return Instruction.Create(OpCodes.Ldarg_1);
                case 2: return Instruction.Create(OpCodes.Ldarg_2);
                case 3: return Instruction.Create(OpCodes.Ldarg_3);
                default: return Instruction.Create(OpCodes.Ldarg, method.Parameters[paramIndex]);
            }
        }


        /// <summary>
        /// Emits: if (field == null) field = new Attr(...named args...); field
        /// The attribute data is read from metadata here, at weave time, and
        /// baked into plain newobj/callvirt/stfld instructions.
        /// </summary>
        private void EmitLoadAttribute(ILProcessor il, FieldDefinition field,
            CustomAttribute attribute, TypeDefinition attributeDef)
        {
            var ready = Instruction.Create(OpCodes.Nop);
            il.Emit(OpCodes.Ldsfld, field);
            il.Emit(OpCodes.Brtrue, ready);

            foreach (var arg in attribute.ConstructorArguments)
                EmitConstant(il, arg.Type, arg.Value);
            il.Emit(OpCodes.Newobj, _module.ImportReference(attribute.Constructor));

            foreach (var prop in attribute.Properties)
            {
                var setter = FindProperty(attributeDef, prop.Name)?.SetMethod;
                if (setter == null)
                    throw new InvalidOperationException("no setter for attribute property " + prop.Name);
                il.Emit(OpCodes.Dup);
                EmitConstant(il, prop.Argument.Type, prop.Argument.Value);
                il.Emit(OpCodes.Callvirt, _module.ImportReference(setter));
            }
            foreach (var fld in attribute.Fields)
            {
                var fieldDef = FindField(attributeDef, fld.Name);
                if (fieldDef == null)
                    throw new InvalidOperationException("no field for attribute argument " + fld.Name);
                il.Emit(OpCodes.Dup);
                EmitConstant(il, fld.Argument.Type, fld.Argument.Value);
                il.Emit(OpCodes.Stfld, _module.ImportReference(fieldDef));
            }

            il.Emit(OpCodes.Stsfld, field);
            il.Append(ready);
            il.Emit(OpCodes.Ldsfld, field);
        }

        // Named attribute arguments may target a property/field declared
        // on a base class of the attribute, so walk the inheritance chain.
        private static PropertyDefinition FindProperty(TypeDefinition type, string name)
        {
            for (var t = type; t != null; t = BaseDefinition(t))
            {
                var property = t.Properties.FirstOrDefault(p => p.Name == name);
                if (property != null)
                    return property;
            }
            return null;
        }

        private static FieldDefinition FindField(TypeDefinition type, string name)
        {
            for (var t = type; t != null; t = BaseDefinition(t))
            {
                var field = t.Fields.FirstOrDefault(f => f.Name == name);
                if (field != null)
                    return field;
            }
            return null;
        }

        private void EmitConstant(ILProcessor il, TypeReference type, object value)
        {
            if (value is CustomAttributeArgument nested)
            {
                EmitConstant(il, nested.Type, nested.Value);
                return;
            }
            if (value == null)
            {
                il.Emit(OpCodes.Ldnull);
                return;
            }
            if (value is TypeReference typeRef)
            {
                il.Emit(OpCodes.Ldtoken, typeRef);
                il.Emit(OpCodes.Call, GetTypeFromHandle());
                return;
            }
            if (value is CustomAttributeArgument[] array)
            {
                var elemType = ((ArrayType)type).ElementType;
                il.Emit(OpCodes.Ldc_I4, array.Length);
                il.Emit(OpCodes.Newarr, elemType);
                for (var i = 0; i < array.Length; i++)
                {
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldc_I4, i);
                    EmitConstant(il, array[i].Type, array[i].Value);
                    il.Emit(StelemOpCode(elemType));
                }
                return;
            }
            switch (value)
            {
                case string s:
                    il.Emit(OpCodes.Ldstr, s);
                    break;
                case bool b:
                    il.Emit(b ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    break;
                case char c:
                    il.Emit(OpCodes.Ldc_I4, (int)c);
                    break;
                case float f:
                    il.Emit(OpCodes.Ldc_R4, f);
                    break;
                case double d:
                    il.Emit(OpCodes.Ldc_R8, d);
                    break;
                case long l:
                    il.Emit(OpCodes.Ldc_I8, l);
                    break;
                case ulong ul:
                    il.Emit(OpCodes.Ldc_I8, unchecked((long)ul));
                    break;
                case uint ui:
                    il.Emit(OpCodes.Ldc_I4, unchecked((int)ui));
                    break;
                default:
                    // sbyte, byte, short, ushort, int and enums (Cecil stores
                    // enum arguments as their underlying integral value).
                    il.Emit(OpCodes.Ldc_I4, Convert.ToInt32(value));
                    break;
            }
        }

        private static OpCode StelemOpCode(TypeReference elemType)
        {
            if (!elemType.IsValueType)
                return OpCodes.Stelem_Ref;

            var name = elemType.FullName;
            // Enum arrays store the underlying integral type; resolve it so
            // e.g. a byte-backed enum uses stelem.i1, not stelem.i4.
            var definition = elemType.Resolve();
            if (definition != null && definition.IsEnum)
            {
                var underlying = definition.Fields.FirstOrDefault(f => f.Name == "value__");
                if (underlying != null)
                    name = underlying.FieldType.FullName;
            }

            switch (name)
            {
                case "System.Boolean":
                case "System.SByte":
                case "System.Byte":
                    return OpCodes.Stelem_I1;
                case "System.Char":
                case "System.Int16":
                case "System.UInt16":
                    return OpCodes.Stelem_I2;
                case "System.Int64":
                case "System.UInt64":
                    return OpCodes.Stelem_I8;
                case "System.Single":
                    return OpCodes.Stelem_R4;
                case "System.Double":
                    return OpCodes.Stelem_R8;
                default:
                    return OpCodes.Stelem_I4;
            }
        }

        private void AddMessage(DiagnosticType type, string text)
        {
            _messages.Add(new DiagnosticMessage
            {
                DiagnosticType = type,
                MessageData = text,
                File = "",
                Line = 0,
                Column = 0,
            });
        }

        private static string Sanitize(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (var c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' ? c : '_');
            return sb.ToString();
        }
    }
}
