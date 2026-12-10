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
    ///   2. A Decorate overload of the attribute class is selected by
    ///      matching the method's signature (Form 1 typed args, then
    ///      Form 2 pre-bound proceed, then Form 3 object fallback).
    ///   3. A wrapper with the original signature is emitted in plain IL:
    ///      it loads a cached attribute instance (created with newobj from
    ///      the attribute data read at weave time) and calls the selected
    ///      Decorate overload directly.
    ///
    /// No reflection is emitted into the woven code. Multiple decorators
    /// on one method are chained outermost-first, like Python.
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
                            "UniDecorator: failed to weave " + method.FullName + ": " + e);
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

            // Resolve every decorator before touching the method, so a
            // resolution failure leaves the method untouched.
            var candidates = new List<Candidate>();
            for (var i = 0; i < attributes.Count; i++)
            {
                var candidate = ResolveCandidate(attributeDefs[i], method, out var sawNonPublic);
                if (candidate == null)
                {
                    if (sawNonPublic)
                    {
                        AddMessage(DiagnosticType.Error,
                            "UniDecorator: Decorate overloads on " + attributeDefs[i].FullName +
                            " must be public. The generated wrapper lives in the decorated" +
                            " method's class and calls Decorate from outside the attribute" +
                            " class, so a non-public Decorate cannot be used.");
                    }
                    else
                    {
                        AddMessage(DiagnosticType.Error,
                            "UniDecorator: no applicable Decorate overload on " +
                            attributeDefs[i].FullName + " for method " + method.FullName +
                            ". Define a Form 1 (typed args), Form 2 (pre-bound proceed)" +
                            " or Form 3 (object) Decorate overload.");
                    }
                    return false;
                }
                candidates.Add(candidate);
            }

            onMutationStarted();
            var current = MoveBody(method);
            for (var i = attributes.Count - 1; i >= 0; i--)
            {
                var shell = i == 0
                    ? method
                    : CreateShell(method, "__decorator_wrapper_" + Sanitize(method.Name) + "_" + i);
                var field = CreateAttributeField(method.DeclaringType, method, attributeDefs[i], i);
                EmitWrapper(shell, current, candidates[i], field, attributes[i], attributeDefs[i], method);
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
        // Decorate overload resolution (done once, at weave time)
        // ------------------------------------------------------------------

        private sealed class Candidate
        {
            public MethodDefinition Definition;
            public int Form; // 1 = typed args, 2 = pre-bound proceed, 3 = object
            public int Depth; // 0 = defined on the attribute class itself
            public TypeReference DelegateType; // proceed delegate type, after substitution
            public MethodReference Reference; // imported + generic-instantiated Decorate
            public bool HasContext; // trailing DecoratorContext parameter
        }

        private const string ContextTypeName = "UniDecorator.DecoratorContext";
        private MethodReference _contextCtor;

        private static int EffectiveParamCount(MethodDefinition def, out bool hasContext)
        {
            var count = def.Parameters.Count;
            hasContext = count > 0 &&
                def.Parameters[count - 1].ParameterType.FullName == ContextTypeName;
            return hasContext ? count - 1 : count;
        }

        private Candidate ResolveCandidate(TypeDefinition attributeDef, MethodDefinition target,
            out bool sawNonPublicDecorate)
        {
            sawNonPublicDecorate = false;
            var found = new List<Candidate>();
            var depth = 0;
            for (var t = attributeDef; t != null && t.FullName != "System.Attribute"; t = BaseDefinition(t), depth++)
            {
                foreach (var def in t.Methods)
                {
                    if (def.Name != "Decorate" || def.IsStatic || def.IsConstructor)
                        continue;
                    if (!def.IsPublic)
                    {
                        sawNonPublicDecorate = true;
                        continue;
                    }
                    if (TryForm1(def, target, depth, out var c1))
                        found.Add(c1);
                    if (TryForm2(def, target, depth, out var c2))
                        found.Add(c2);
                    if (TryForm3(def, target, depth, out var c3))
                        found.Add(c3);
                }
            }
            return found
                .OrderBy(c => c.Form)
                .ThenBy(c => c.Depth)
                .ThenBy(c => c.Definition.HasGenericParameters ? 1 : 0)
                .FirstOrDefault();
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

        private bool TryForm1(MethodDefinition def, MethodDefinition target, int depth, out Candidate candidate)
        {
            candidate = null;
            var ps = def.Parameters;
            var count = EffectiveParamCount(def, out var hasContext);
            if (count == 0)
                return false;

            var subst = new Dictionary<GenericParameter, TypeReference>();
            var first = ps[0].ParameterType;
            var argTypes = target.Parameters.Select(p => p.ParameterType).ToList();
            var isVoid = target.ReturnType.FullName == "System.Void";

            if (isVoid && argTypes.Count == 0)
            {
                if (first.FullName != "System.Action")
                    return false;
            }
            else
            {
                if (!(first is GenericInstanceType git))
                    return false;
                var expected = isVoid
                    ? "System.Action`" + argTypes.Count
                    : "System.Func`" + (argTypes.Count + 1);
                if (git.ElementType.FullName != expected)
                    return false;
                var concrete = new List<TypeReference>(argTypes);
                if (!isVoid)
                    concrete.Add(target.ReturnType);
                if (git.GenericArguments.Count != concrete.Count)
                    return false;
                for (var i = 0; i < concrete.Count; i++)
                    if (!Unify(git.GenericArguments[i], concrete[i], subst))
                        return false;
            }

            if (isVoid)
            {
                if (def.ReturnType.FullName != "System.Void")
                    return false;
            }
            else if (!Unify(def.ReturnType, target.ReturnType, subst))
            {
                return false;
            }

            if (count - 1 != argTypes.Count)
                return false;
            for (var i = 0; i < argTypes.Count; i++)
                if (!Unify(ps[i + 1].ParameterType, argTypes[i], subst))
                    return false;

            if (!AllBound(def, subst))
                return false;

            candidate = new Candidate
            {
                Definition = def,
                Form = 1,
                Depth = depth,
                DelegateType = _module.ImportReference(ApplySubst(first, subst)),
                Reference = BuildReference(def, subst),
                HasContext = hasContext,
            };
            return true;
        }

        private bool TryForm2(MethodDefinition def, MethodDefinition target, int depth, out Candidate candidate)
        {
            candidate = null;
            var ps = def.Parameters;
            var count = EffectiveParamCount(def, out var hasContext);
            if (count != 1)
                return false;

            var subst = new Dictionary<GenericParameter, TypeReference>();
            var first = ps[0].ParameterType;
            var isVoid = target.ReturnType.FullName == "System.Void";

            if (isVoid)
            {
                if (first.FullName != "System.Action")
                    return false;
                if (def.ReturnType.FullName != "System.Void")
                    return false;
            }
            else
            {
                if (!(first is GenericInstanceType git))
                    return false;
                if (git.ElementType.FullName != "System.Func`1")
                    return false;
                if (!Unify(git.GenericArguments[0], target.ReturnType, subst))
                    return false;
                if (!Unify(def.ReturnType, target.ReturnType, subst))
                    return false;
            }

            if (!AllBound(def, subst))
                return false;

            candidate = new Candidate
            {
                Definition = def,
                Form = 2,
                Depth = depth,
                DelegateType = _module.ImportReference(ApplySubst(first, subst)),
                Reference = BuildReference(def, subst),
                HasContext = hasContext,
            };
            return true;
        }

        private bool TryForm3(MethodDefinition def, MethodDefinition target, int depth, out Candidate candidate)
        {
            candidate = null;
            var ps = def.Parameters;
            var count = EffectiveParamCount(def, out var hasContext);
            if (count != 2)
                return false;
            if (def.ReturnType.FullName != "System.Object")
                return false;
            if (!(ps[0].ParameterType is GenericInstanceType git))
                return false;
            if (git.ElementType.FullName != "System.Func`2")
                return false;
            if (!IsObjectArray(git.GenericArguments[0]))
                return false;
            if (git.GenericArguments[1].FullName != "System.Object")
                return false;
            if (!IsObjectArray(ps[1].ParameterType))
                return false;

            candidate = new Candidate
            {
                Definition = def,
                Form = 3,
                Depth = depth,
                DelegateType = _module.ImportReference(ps[0].ParameterType),
                Reference = _module.ImportReference(def),
                HasContext = hasContext,
            };
            return true;
        }

        private static bool IsObjectArray(TypeReference type)
        {
            return type is ArrayType arr && arr.ElementType.FullName == "System.Object";
        }

        private static bool AllBound(MethodDefinition def, Dictionary<GenericParameter, TypeReference> subst)
        {
            return !def.HasGenericParameters || def.GenericParameters.All(gp => subst.ContainsKey(gp));
        }

        private MethodReference BuildReference(MethodDefinition def, Dictionary<GenericParameter, TypeReference> subst)
        {
            var reference = _module.ImportReference(def);
            if (!def.HasGenericParameters)
                return reference;
            var instance = new GenericInstanceMethod(reference);
            foreach (var gp in def.GenericParameters.OrderBy(g => g.Position))
                instance.GenericArguments.Add(subst[gp]);
            return instance;
        }

        private static bool Unify(TypeReference pattern, TypeReference concrete,
            Dictionary<GenericParameter, TypeReference> subst)
        {
            if (pattern is GenericParameter gp)
            {
                if (subst.TryGetValue(gp, out var existing))
                    return existing.FullName == concrete.FullName;
                subst[gp] = concrete;
                return true;
            }
            if (pattern is GenericInstanceType pg)
            {
                if (!(concrete is GenericInstanceType cg))
                    return false;
                if (pg.ElementType.FullName != cg.ElementType.FullName)
                    return false;
                if (pg.GenericArguments.Count != cg.GenericArguments.Count)
                    return false;
                for (var i = 0; i < pg.GenericArguments.Count; i++)
                    if (!Unify(pg.GenericArguments[i], cg.GenericArguments[i], subst))
                        return false;
                return true;
            }
            if (pattern is ArrayType pa)
            {
                return concrete is ArrayType ca && Unify(pa.ElementType, ca.ElementType, subst);
            }
            if (pattern is ByReferenceType)
                return false;
            return pattern.FullName == concrete.FullName;
        }

        private static TypeReference ApplySubst(TypeReference type,
            Dictionary<GenericParameter, TypeReference> subst)
        {
            if (type is GenericParameter gp)
                return subst.TryGetValue(gp, out var value) ? value : type;
            if (type is GenericInstanceType git)
            {
                var result = new GenericInstanceType(git.ElementType);
                foreach (var arg in git.GenericArguments)
                    result.GenericArguments.Add(ApplySubst(arg, subst));
                return result;
            }
            if (type is ArrayType arr)
                return new ArrayType(ApplySubst(arr.ElementType, subst), arr.Rank);
            return type;
        }

        // ------------------------------------------------------------------
        // Wrapper emission
        // ------------------------------------------------------------------

        private FieldDefinition CreateAttributeField(TypeDefinition declaringType,
            MethodDefinition method, TypeDefinition attributeDef, int index)
        {
            var field = new FieldDefinition(
                "__decorator_" + Sanitize(method.Name) + "_" + index + "_" +
                Sanitize(attributeDef.Name) + "_" + _counter++,
                FieldAttributes.Private | FieldAttributes.Static,
                _module.ImportReference(attributeDef));
            declaringType.Fields.Add(field);
            return field;
        }

        private void EmitWrapper(MethodDefinition shell, MethodDefinition proceedTarget,
            Candidate candidate, FieldDefinition attributeField,
            CustomAttribute attribute, TypeDefinition attributeDef, MethodDefinition original)
        {
            var body = new MethodBody(shell);
            shell.Body = body;
            body.InitLocals = true;
            body.MaxStackSize = 32;
            var il = body.GetILProcessor();

            EmitLoadAttribute(il, attributeField, attribute, attributeDef);
            switch (candidate.Form)
            {
                case 1:
                    EmitForm1(il, shell, proceedTarget, candidate, original);
                    break;
                case 2:
                    EmitForm2(il, body, shell, proceedTarget, candidate, original);
                    break;
                default:
                    EmitForm3(il, body, shell, proceedTarget, candidate, original);
                    break;
            }
        }

        private void EmitContext(ILProcessor il, MethodDefinition original, Candidate candidate)
        {
            il.Emit(OpCodes.Ldstr, original.Name);
            il.Emit(OpCodes.Ldstr, original.DeclaringType.FullName);
            il.Emit(OpCodes.Ldstr, original.DeclaringType.FullName + "." + original.Name);
            il.Emit(OpCodes.Newobj, ContextConstructor(candidate.Definition));
        }

        private MethodReference ContextConstructor(MethodDefinition decorateDef)
        {
            if (_contextCtor != null)
                return _contextCtor;

            TypeDefinition contextDef = null;
            var module = decorateDef.DeclaringType.Module;
            contextDef = module.GetType(ContextTypeName);
            if (contextDef == null && module.AssemblyResolver != null)
            {
                foreach (var reference in module.AssemblyReferences)
                {
                    var resolved = module.AssemblyResolver.Resolve(reference);
                    if (resolved == null)
                        continue;
                    contextDef = resolved.MainModule.GetType(ContextTypeName);
                    if (contextDef != null)
                        break;
                }
            }
            if (contextDef == null)
                throw new InvalidOperationException(ContextTypeName + " not found");

            var ctor = contextDef.Methods.First(m =>
                m.IsConstructor && m.Parameters.Count == 3 &&
                m.Parameters.All(p => p.ParameterType.FullName == "System.String"));
            _contextCtor = _module.ImportReference(ctor);
            return _contextCtor;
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

        private void EmitForm1(ILProcessor il, MethodDefinition shell,
            MethodDefinition proceedTarget, Candidate candidate, MethodDefinition original)
        {
            if (shell.IsStatic)
                il.Emit(OpCodes.Ldnull);
            else
                il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldftn, proceedTarget);
            il.Emit(OpCodes.Newobj, DelegateConstructor(candidate.DelegateType));
            for (var i = 0; i < shell.Parameters.Count; i++)
                EmitLdarg(il, shell, i);
            if (candidate.HasContext)
                EmitContext(il, original, candidate);
            il.Emit(OpCodes.Callvirt, candidate.Reference);
            il.Emit(OpCodes.Ret);
        }

        private void EmitForm2(ILProcessor il, MethodBody body, MethodDefinition shell,
            MethodDefinition proceedTarget, Candidate candidate, MethodDefinition original)
        {
            var closure = CreateClosure(shell, proceedTarget);
            var local = new VariableDefinition(closure.Type);
            body.Variables.Add(local);

            il.Emit(OpCodes.Newobj, closure.Constructor);
            il.Emit(OpCodes.Stloc, local);
            if (!shell.IsStatic)
            {
                il.Emit(OpCodes.Ldloc, local);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Stfld, closure.TargetField);
            }
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                il.Emit(OpCodes.Ldloc, local);
                EmitLdarg(il, shell, i);
                il.Emit(OpCodes.Stfld, closure.ArgFields[i]);
            }
            il.Emit(OpCodes.Ldloc, local);
            il.Emit(OpCodes.Ldftn, closure.Run);
            il.Emit(OpCodes.Newobj, DelegateConstructor(candidate.DelegateType));
            if (candidate.HasContext)
                EmitContext(il, original, candidate);
            il.Emit(OpCodes.Callvirt, candidate.Reference);
            il.Emit(OpCodes.Ret);
        }

        private void EmitForm3(ILProcessor il, MethodBody body, MethodDefinition shell,
            MethodDefinition proceedTarget, Candidate candidate, MethodDefinition original)
        {
            var adapter = CreateAdapter(shell, proceedTarget);
            var objectType = _module.TypeSystem.Object;
            var arrayLocal = new VariableDefinition(new ArrayType(objectType));
            body.Variables.Add(arrayLocal);

            il.Emit(OpCodes.Ldc_I4, shell.Parameters.Count);
            il.Emit(OpCodes.Newarr, objectType);
            il.Emit(OpCodes.Stloc, arrayLocal);
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                il.Emit(OpCodes.Ldloc, arrayLocal);
                il.Emit(OpCodes.Ldc_I4, i);
                EmitLdarg(il, shell, i);
                if (shell.Parameters[i].ParameterType.IsValueType)
                    il.Emit(OpCodes.Box, shell.Parameters[i].ParameterType);
                il.Emit(OpCodes.Stelem_Ref);
            }

            if (shell.IsStatic)
                il.Emit(OpCodes.Ldnull);
            else
                il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldftn, adapter);
            il.Emit(OpCodes.Newobj, DelegateConstructor(candidate.DelegateType));
            il.Emit(OpCodes.Ldloc, arrayLocal);
            if (candidate.HasContext)
                EmitContext(il, original, candidate);
            il.Emit(OpCodes.Callvirt, candidate.Reference);

            var returnType = shell.ReturnType;
            if (returnType.FullName == "System.Void")
            {
                il.Emit(OpCodes.Pop);
                il.Emit(OpCodes.Ret);
            }
            else if (returnType.IsValueType)
            {
                // A null result (Python's None) becomes default(T).
                var resultLocal = new VariableDefinition(objectType);
                var valueLocal = new VariableDefinition(returnType);
                body.Variables.Add(resultLocal);
                body.Variables.Add(valueLocal);
                var defaultStart = Instruction.Create(OpCodes.Ldloca_S, valueLocal);
                il.Emit(OpCodes.Stloc, resultLocal);
                il.Emit(OpCodes.Ldloc, resultLocal);
                il.Emit(OpCodes.Brfalse, defaultStart);
                il.Emit(OpCodes.Ldloc, resultLocal);
                il.Emit(OpCodes.Unbox_Any, returnType);
                il.Emit(OpCodes.Ret);
                il.Append(defaultStart);
                il.Emit(OpCodes.Initobj, returnType);
                il.Emit(OpCodes.Ldloc, valueLocal);
                il.Emit(OpCodes.Ret);
            }
            else
            {
                il.Emit(OpCodes.Castclass, returnType);
                il.Emit(OpCodes.Ret);
            }
        }

        // ------------------------------------------------------------------
        // Generated helper types/methods
        // ------------------------------------------------------------------

        private sealed class ClosureInfo
        {
            public TypeDefinition Type;
            public MethodReference Constructor;
            public MethodDefinition Run;
            public FieldDefinition TargetField;
            public List<FieldDefinition> ArgFields;
        }

        private ClosureInfo CreateClosure(MethodDefinition shell, MethodDefinition proceedTarget)
        {
            var objectRef = _module.TypeSystem.Object;
            var type = new TypeDefinition("",
                "__DecoratorClosure_" + Sanitize(shell.Name) + "_" + _counter++,
                TypeAttributes.NestedPrivate | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                objectRef);
            shell.DeclaringType.NestedTypes.Add(type);

            FieldDefinition targetField = null;
            if (!shell.IsStatic)
            {
                targetField = new FieldDefinition("__target", FieldAttributes.Public, shell.DeclaringType);
                type.Fields.Add(targetField);
            }
            var argFields = new List<FieldDefinition>();
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                var f = new FieldDefinition("__arg" + i, FieldAttributes.Public,
                    shell.Parameters[i].ParameterType);
                type.Fields.Add(f);
                argFields.Add(f);
            }

            var ctor = new MethodDefinition(".ctor",
                MethodAttributes.Public | MethodAttributes.HideBySig |
                MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                _module.TypeSystem.Void);
            type.Methods.Add(ctor);
            var ctorBody = new MethodBody(ctor);
            ctor.Body = ctorBody;
            ctorBody.MaxStackSize = 8;
            var cil = ctorBody.GetILProcessor();
            cil.Emit(OpCodes.Ldarg_0);
            cil.Emit(OpCodes.Call, new MethodReference(".ctor",
                _module.TypeSystem.Void, _module.TypeSystem.Object) { HasThis = true });
            cil.Emit(OpCodes.Ret);

            var run = new MethodDefinition("Run",
                MethodAttributes.Public | MethodAttributes.HideBySig, shell.ReturnType);
            type.Methods.Add(run);
            var runBody = new MethodBody(run);
            run.Body = runBody;
            runBody.MaxStackSize = 8;
            var ril = runBody.GetILProcessor();
            if (!shell.IsStatic)
            {
                ril.Emit(OpCodes.Ldarg_0);
                ril.Emit(OpCodes.Ldfld, targetField);
            }
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                ril.Emit(OpCodes.Ldarg_0);
                ril.Emit(OpCodes.Ldfld, argFields[i]);
            }
            ril.Emit(OpCodes.Call, proceedTarget);
            ril.Emit(OpCodes.Ret);

            return new ClosureInfo
            {
                Type = type,
                Constructor = _module.ImportReference(ctor),
                Run = run,
                TargetField = targetField,
                ArgFields = argFields,
            };
        }

        private MethodDefinition CreateAdapter(MethodDefinition shell, MethodDefinition proceedTarget)
        {
            var attrs = MethodAttributes.Assembly | MethodAttributes.HideBySig;
            if (shell.IsStatic)
                attrs |= MethodAttributes.Static;
            var adapter = new MethodDefinition(
                "__decorator_adapter_" + Sanitize(shell.Name) + "_" + _counter++,
                attrs, _module.TypeSystem.Object)
            {
                HasThis = !shell.IsStatic,
            };
            adapter.Parameters.Add(new ParameterDefinition("args", ParameterAttributes.None,
                new ArrayType(_module.TypeSystem.Object)));
            shell.DeclaringType.Methods.Add(adapter);

            var body = new MethodBody(adapter);
            adapter.Body = body;
            body.MaxStackSize = 8;
            var il = body.GetILProcessor();
            if (!shell.IsStatic)
                il.Emit(OpCodes.Ldarg_0);
            for (var i = 0; i < shell.Parameters.Count; i++)
            {
                il.Emit(OpCodes.Ldarg, adapter.Parameters[0]);
                il.Emit(OpCodes.Ldc_I4, i);
                il.Emit(OpCodes.Ldelem_Ref);
                var paramType = shell.Parameters[i].ParameterType;
                if (paramType.IsValueType)
                    il.Emit(OpCodes.Unbox_Any, paramType);
                else
                    il.Emit(OpCodes.Castclass, paramType);
            }
            il.Emit(OpCodes.Call, proceedTarget);
            var returnType = shell.ReturnType;
            if (returnType.FullName == "System.Void")
                il.Emit(OpCodes.Ldnull);
            else if (returnType.IsValueType)
                il.Emit(OpCodes.Box, returnType);
            il.Emit(OpCodes.Ret);
            return adapter;
        }

        // ------------------------------------------------------------------
        // Small emission helpers
        // ------------------------------------------------------------------

        private MethodReference DelegateConstructor(TypeReference delegateType)
        {
            var ctor = new MethodReference(".ctor", _module.TypeSystem.Void, delegateType)
            {
                HasThis = true,
            };
            ctor.Parameters.Add(new ParameterDefinition(_module.TypeSystem.Object));
            ctor.Parameters.Add(new ParameterDefinition(_module.TypeSystem.IntPtr));
            return ctor;
        }

        private static void EmitLdarg(ILProcessor il, MethodDefinition method, int paramIndex)
        {
            var slot = paramIndex + (method.IsStatic ? 0 : 1);
            switch (slot)
            {
                case 0: il.Emit(OpCodes.Ldarg_0); break;
                case 1: il.Emit(OpCodes.Ldarg_1); break;
                case 2: il.Emit(OpCodes.Ldarg_2); break;
                case 3: il.Emit(OpCodes.Ldarg_3); break;
                default: il.Emit(OpCodes.Ldarg, method.Parameters[paramIndex]); break;
            }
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
                if (_getTypeFromHandle == null)
                {
                    // Build the reference from metadata scoped to the target
                    // module's core library. Importing it from the host
                    // runtime's reflection types (typeof(Type).GetMethod(...))
                    // would scope it to System.Private.CoreLib and poison
                    // the woven assembly's references.
                    var coreLibrary = _module.TypeSystem.CoreLibrary;
                    var typeType = new TypeReference("System", "Type", _module, coreLibrary);
                    var handleType = new TypeReference("System", "RuntimeTypeHandle", _module, coreLibrary);
                    var m = new MethodReference("GetTypeFromHandle", typeType, typeType);
                    m.Parameters.Add(new ParameterDefinition(handleType));
                    _getTypeFromHandle = m;
                }
                il.Emit(OpCodes.Call, _getTypeFromHandle);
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
