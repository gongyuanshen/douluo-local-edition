using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;
using Google.Protobuf;

namespace LocalEdition.Server;

// Compiled structural deep cloner and OperationRecord equality checker for SaveData.
// Eliminates full-save JSON serialization/deserialization on Commit and Read while preserving
// exact field-for-field isolation and zero shared mutable state between published and draft roots.
internal static class SaveDataCloner
{
    private static readonly Assembly ServerAssembly = typeof(SaveData).Assembly;
    private static readonly MethodInfo MemberwiseCloneMethod =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MethodInfo CloneBytesMethod =
        typeof(SaveDataCloner).GetMethod(nameof(CloneBytes), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo StringEqualsOrdinalMethod =
        typeof(SaveDataCloner).GetMethod(nameof(StringsEqualOrdinal), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo DoubleBitsEqualMethod =
        typeof(SaveDataCloner).GetMethod(nameof(DoubleBitsEqual), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo FloatBitsEqualMethod =
        typeof(SaveDataCloner).GetMethod(nameof(FloatBitsEqual), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo DecimalBitsEqualMethod =
        typeof(SaveDataCloner).GetMethod(nameof(DecimalBitsEqual), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo DateTimeExactEqualMethod =
        typeof(SaveDataCloner).GetMethod(nameof(DateTimeExactEqual), BindingFlags.Static | BindingFlags.NonPublic)!;
    private static readonly MethodInfo DateTimeOffsetExactEqualMethod =
        typeof(SaveDataCloner).GetMethod(nameof(DateTimeOffsetExactEqual), BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly ClonerEngine DraftEngine = new(copyByteArrays: false);
    private static readonly ClonerEngine DetachedEngine = new(copyByteArrays: true);
    private static readonly EqualityEngine DraftEqualityEngine = new();

    private static readonly Func<SaveData, SaveData> DraftSaveCloner = DraftEngine.GetCloner<SaveData>();
    private static readonly Func<SaveData, SaveData> DetachedSaveCloner = DetachedEngine.GetCloner<SaveData>();
    private static readonly Func<OperationRecord, OperationRecord, bool> OperationRecordComparer =
        DraftEqualityEngine.GetComparer<OperationRecord>();

    // Draft clone: isolates every mutable object/collection/array in SaveData while sharing immutable
    // byte[] binary payloads (World/PartnerState/Response/etc.) zero-copy. TicketSigningKey (32 B) is
    // copied defensively as an extra safety belt. FormationReceiptAuthority keeps reference identity.
    internal static SaveData CloneDraft(SaveData source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var copy = DraftSaveCloner(source);
        if (copy.TicketSigningKey is not null)
            copy.TicketSigningKey = copy.TicketSigningKey.Length == 0 ? Array.Empty<byte>() : copy.TicketSigningKey.ToArray();
        return copy;
    }

    // Detached clone (for public Read / ReadBusiness / ReadStartupSnapshot): deep-copies every
    // mutable object, collection, and byte[] (zero JSON/Base64) so external callers mutating even
    // byte[] elements in place can never affect the published snapshot.
    internal static SaveData CloneDetached(SaveData source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return DetachedSaveCloner(source);
    }

    // Exact structural equality between an already-verified origin OperationRecord and a draft
    // OperationRecord. Treats byte[] and deeply-immutable records as ReferenceEquals (sound with
    // zero false positives: any replaced blob or changed field returns false -> full SHA-256).
    internal static bool AreOperationRecordsEqual(OperationRecord left, OperationRecord right) =>
        OperationRecordComparer(left, right);

    // Exhaustively validates and pre-compiles every type reachable from SaveData in both modes,
    // failing closed if any unhandled type is ever introduced into SaveData.
    internal static GraphVerification VerifyFullGraphSupported()
    {
        var visited = new HashSet<Type>();
        var queue = new Queue<Type>();
        queue.Enqueue(typeof(SaveData));
        visited.Add(typeof(SaveData));
        while (queue.Count > 0)
        {
            var raw = queue.Dequeue();
            var t = Nullable.GetUnderlyingType(raw) ?? raw;
            if (IsPrimitiveLike(t) || t == typeof(byte[]) || t == typeof(FormationReceiptAuthority))
                continue;
            if (t.IsArray)
            {
                if (!t.IsSZArray) throw new NotSupportedException($"Non-SZ array type is not supported: {t.FullName}");
                var elem = t.GetElementType()!;
                if (visited.Add(elem)) queue.Enqueue(elem);
                _ = DraftEngine.GetOrCompile(t);
                _ = DetachedEngine.GetOrCompile(t);
                continue;
            }
            if (t.IsGenericType)
            {
                var def = t.GetGenericTypeDefinition();
                if (def == typeof(List<>) || def == typeof(HashSet<>) || def == typeof(Dictionary<,>) ||
                    def == typeof(IReadOnlyList<>) || def == typeof(IReadOnlyDictionary<,>))
                {
                    foreach (var arg in t.GetGenericArguments())
                        if (visited.Add(arg)) queue.Enqueue(arg);
                    _ = DraftEngine.GetOrCompile(t);
                    _ = DetachedEngine.GetOrCompile(t);
                    continue;
                }
            }
            if (typeof(IMessage).IsAssignableFrom(t))
            {
                _ = DraftEngine.GetOrCompile(t);
                _ = DetachedEngine.GetOrCompile(t);
                continue;
            }
            if (t.Assembly != ServerAssembly || t.IsInterface || t.IsAbstract || (t.IsClass && !t.IsSealed))
                throw new NotSupportedException($"SaveDataCloner does not support type: {t.FullName}");

            _ = DraftEngine.GetOrCompile(t);
            _ = DetachedEngine.GetOrCompile(t);
            foreach (var field in GetAllInstanceFields(t))
                if (visited.Add(field.FieldType)) queue.Enqueue(field.FieldType);
        }

        // Also validate full OperationRecord equality graph.
        var opVisited = new HashSet<Type>();
        var opQueue = new Queue<Type>();
        opQueue.Enqueue(typeof(OperationRecord));
        opVisited.Add(typeof(OperationRecord));
        while (opQueue.Count > 0)
        {
            var raw = opQueue.Dequeue();
            var t = Nullable.GetUnderlyingType(raw) ?? raw;
            if (IsPrimitiveLike(t) || t == typeof(byte[]) || t == typeof(FormationReceiptAuthority))
                continue;
            _ = DraftEqualityEngine.GetOrCompile(t);
            if (t.IsArray)
            {
                var elem = t.GetElementType()!;
                if (opVisited.Add(elem)) opQueue.Enqueue(elem);
            }
            else if (t.IsGenericType && t.Assembly != ServerAssembly)
            {
                foreach (var arg in t.GetGenericArguments())
                    if (opVisited.Add(arg)) opQueue.Enqueue(arg);
            }
            else if (t.Assembly == ServerAssembly && !t.IsEnum)
            {
                foreach (var field in GetAllInstanceFields(t))
                    if (opVisited.Add(field.FieldType)) opQueue.Enqueue(field.FieldType);
            }
        }

        return new GraphVerification(visited.Count, opVisited.Count);
    }

    internal readonly record struct GraphVerification(int SaveDataTypeCount, int OperationRecordTypeCount);

    private static bool IsPrimitiveLike(Type type)
    {
        var t = Nullable.GetUnderlyingType(type) ?? type;
        return t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) ||
               t == typeof(Guid) || t == typeof(DateTime) || t == typeof(DateTimeOffset) ||
               t == typeof(DateOnly) || t == typeof(TimeOnly) || t == typeof(TimeSpan);
    }

    private static List<FieldInfo> GetAllInstanceFields(Type type)
    {
        var fields = new List<FieldInfo>();
        for (var current = type; current is not null && current != typeof(object) && current != typeof(ValueType); current = current.BaseType)
        {
            fields.AddRange(current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
        }
        return fields;
    }

    private static byte[]? CloneBytes(byte[]? source) =>
        source is null ? null : source.Length == 0 ? Array.Empty<byte>() : source.ToArray();

    private static bool StringsEqualOrdinal(string? left, string? right) =>
        string.Equals(left, right, StringComparison.Ordinal);

    private static bool DoubleBitsEqual(double left, double right) =>
        BitConverter.DoubleToInt64Bits(left) == BitConverter.DoubleToInt64Bits(right);

    private static bool FloatBitsEqual(float left, float right) =>
        BitConverter.SingleToInt32Bits(left) == BitConverter.SingleToInt32Bits(right);

    private static bool DecimalBitsEqual(decimal left, decimal right)
    {
        Span<int> l = stackalloc int[4];
        Span<int> r = stackalloc int[4];
        decimal.GetBits(left, l);
        decimal.GetBits(right, r);
        return l.SequenceEqual(r);
    }

    private sealed class DecimalFieldProbe
    {
        public decimal Amount { get; set; }
        public decimal? OptionalAmount { get; set; }
    }

    private static bool DateTimeExactEqual(DateTime left, DateTime right) =>
        left.Ticks == right.Ticks && left.Kind == right.Kind;

    private static bool DateTimeOffsetExactEqual(DateTimeOffset left, DateTimeOffset right) =>
        left.Ticks == right.Ticks && left.Offset == right.Offset;

    private sealed class CloneSlot<T>
    {
        public Func<T, T> Invoke = null!;
    }

    private sealed class ClonerEngine(bool copyByteArrays)
    {
        private readonly object _compileGate = new();
        private readonly ConcurrentDictionary<Type, bool> _immutableCache = new();
        private readonly ConcurrentDictionary<Type, Delegate> _cloners = new();
        private readonly Dictionary<Type, object> _slots = new();

        internal Func<T, T> GetCloner<T>() => (Func<T, T>)GetOrCompile(typeof(T));

        internal Delegate GetOrCompile(Type type)
        {
            if (_cloners.TryGetValue(type, out var existing)) return existing;
            lock (_compileGate)
            {
                if (_cloners.TryGetValue(type, out existing)) return existing;
                return CompileLocked(type);
            }
        }

        internal bool IsDeeplyImmutable(Type type)
        {
            if (_immutableCache.TryGetValue(type, out var cached)) return cached;
            lock (_compileGate)
            {
                return ComputeImmutableLocked(type, new HashSet<Type>());
            }
        }

        private bool ComputeImmutableLocked(Type type, HashSet<Type> visiting)
        {
            var t = Nullable.GetUnderlyingType(type) ?? type;
            if (_immutableCache.TryGetValue(t, out var cached)) return cached;
            if (IsPrimitiveLike(t) || t == typeof(FormationReceiptAuthority))
            {
                _immutableCache[t] = true;
                return true;
            }
            if (t == typeof(byte[]))
            {
                var result = !copyByteArrays;
                _immutableCache[t] = result;
                return result;
            }
            if (t.IsArray || typeof(IMessage).IsAssignableFrom(t) || t.Assembly != ServerAssembly ||
                t.IsInterface || t.IsAbstract || (t.IsClass && !t.IsSealed))
            {
                _immutableCache[t] = false;
                return false;
            }
            if (!visiting.Add(t)) return false;

            var immutable = true;
            foreach (var field in GetAllInstanceFields(t))
            {
                if (!field.IsInitOnly || !ComputeImmutableLocked(field.FieldType, visiting))
                {
                    immutable = false;
                    break;
                }
            }
            visiting.Remove(t);
            _immutableCache[t] = immutable;
            return immutable;
        }

        private object GetOrCreateSlotLocked(Type type)
        {
            if (_slots.TryGetValue(type, out var existing)) return existing;
            var slotType = typeof(CloneSlot<>).MakeGenericType(type);
            var slot = Activator.CreateInstance(slotType)!;
            _slots[type] = slot;
            if (_cloners.TryGetValue(type, out var compiled))
                slotType.GetField("Invoke")!.SetValue(slot, compiled);
            else
            {
                var built = CompileLocked(type);
                slotType.GetField("Invoke")!.SetValue(slot, built);
            }
            return slot;
        }

        private Delegate CompileLocked(Type type)
        {
            if (_cloners.TryGetValue(type, out var existing)) return existing;

            if (IsDeeplyImmutable(type))
                return Cache(type, MakeIdentity(type));

            if (type == typeof(byte[]))
                return Cache(type, (Func<byte[]?, byte[]?>)CloneBytes);

            if (type.IsArray)
            {
                if (!type.IsSZArray) throw new NotSupportedException($"Multi-dimensional arrays are not supported: {type.FullName}");
                var elem = type.GetElementType()!;
                Delegate del = IsDeeplyImmutable(elem)
                    ? typeof(ClonerEngine).GetMethod(nameof(CloneImmutableArray), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(elem).CreateDelegate(typeof(Func<,>).MakeGenericType(type, type))
                    : (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateMutableArrayCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                return Cache(type, del);
            }

            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                var args = type.GetGenericArguments();
                if (def == typeof(List<>))
                {
                    var elem = args[0];
                    Delegate del = IsDeeplyImmutable(elem)
                        ? typeof(ClonerEngine).GetMethod(nameof(CloneImmutableList), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(elem).CreateDelegate(typeof(Func<,>).MakeGenericType(type, type))
                        : (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateMutableListCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                    return Cache(type, del);
                }
                if (def == typeof(HashSet<>))
                {
                    var elem = args[0];
                    Delegate del = IsDeeplyImmutable(elem)
                        ? typeof(ClonerEngine).GetMethod(nameof(CloneImmutableHashSet), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(elem).CreateDelegate(typeof(Func<,>).MakeGenericType(type, type))
                        : (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateMutableHashSetCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                    return Cache(type, del);
                }
                if (def == typeof(Dictionary<,>))
                {
                    var key = args[0];
                    var val = args[1];
                    var keyImm = IsDeeplyImmutable(key);
                    var valImm = IsDeeplyImmutable(val);
                    Delegate del;
                    if (keyImm && valImm)
                    {
                        del = typeof(ClonerEngine).GetMethod(nameof(CloneImmutableDictionary), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(key, val).CreateDelegate(typeof(Func<,>).MakeGenericType(type, type));
                    }
                    else if (keyImm)
                    {
                        del = (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateImmutableKeyDictionaryCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(key, val).Invoke(null, [CompileLocked(val)])!;
                    }
                    else
                    {
                        del = (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateGeneralDictionaryCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                            .MakeGenericMethod(key, val).Invoke(null, [CompileLocked(key), CompileLocked(val)])!;
                    }
                    return Cache(type, del);
                }
                if (def == typeof(IReadOnlyList<>))
                {
                    var elem = args[0];
                    var arrayCloner = CompileLocked(elem.MakeArrayType());
                    var listCloner = CompileLocked(typeof(List<>).MakeGenericType(elem));
                    var elemCloner = IsDeeplyImmutable(elem) ? null : CompileLocked(elem);
                    var del = (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateReadOnlyListCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(elem).Invoke(null, [arrayCloner, listCloner, elemCloner])!;
                    return Cache(type, del);
                }
                if (def == typeof(IReadOnlyDictionary<,>))
                {
                    var key = args[0];
                    var val = args[1];
                    var dictCloner = CompileLocked(typeof(Dictionary<,>).MakeGenericType(key, val));
                    var keyCloner = IsDeeplyImmutable(key) ? null : CompileLocked(key);
                    var valCloner = IsDeeplyImmutable(val) ? null : CompileLocked(val);
                    var del = (Delegate)typeof(ClonerEngine).GetMethod(nameof(CreateReadOnlyDictionaryCloner), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(key, val).Invoke(null, [dictCloner, keyCloner, valCloner])!;
                    return Cache(type, del);
                }
            }

            if (typeof(IMessage).IsAssignableFrom(type))
            {
                var iface = type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IDeepCloneable<>));
                if (iface is null || iface.GetGenericArguments()[0] != type)
                    throw new NotSupportedException($"Protobuf type lacks IDeepCloneable<{type.Name}>: {type.FullName}");
                var del = typeof(ClonerEngine).GetMethod(nameof(CloneProto), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(type).CreateDelegate(typeof(Func<,>).MakeGenericType(type, type));
                return Cache(type, del);
            }

            if (type.Assembly != ServerAssembly || type.IsInterface || type.IsAbstract || (type.IsClass && !type.IsSealed))
                throw new NotSupportedException($"SaveDataCloner cannot clone unsupported type: {type.FullName}");

            if (type.IsValueType)
                throw new NotSupportedException($"SaveDataCloner encountered mutable value type: {type.FullName}");

            return CompileSealedClassLocked(type);
        }

        private Delegate CompileSealedClassLocked(Type type)
        {
            // Reserve a slot first so any recursive reference to `type` resolves cleanly.
            var slotType = typeof(CloneSlot<>).MakeGenericType(type);
            if (!_slots.TryGetValue(type, out var selfSlot))
            {
                selfSlot = Activator.CreateInstance(slotType)!;
                _slots[type] = selfSlot;
            }

            var fieldsToClone = new List<FieldInfo>();
            foreach (var field in GetAllInstanceFields(type))
            {
                if (!IsDeeplyImmutable(field.FieldType))
                {
                    if (field.FieldType.IsValueType)
                        throw new NotSupportedException($"SaveDataCloner encountered mutable value-type field: {type.FullName}.{field.Name}");
                    fieldsToClone.Add(field);
                }
            }

            var childSlots = new List<object>();
            var fieldSlotIndices = new int[fieldsToClone.Count];
            for (var i = 0; i < fieldsToClone.Count; i++)
            {
                var ft = fieldsToClone[i].FieldType;
                if (ft == typeof(byte[]))
                {
                    fieldSlotIndices[i] = -1; // direct static call to CloneBytes
                }
                else
                {
                    fieldSlotIndices[i] = childSlots.Count;
                    childSlots.Add(GetOrCreateSlotLocked(ft));
                }
            }

            var slotsArray = childSlots.ToArray();
            var dm = new DynamicMethod(
                name: $"Clone_{(copyByteArrays ? "Detached" : "Draft")}_{type.Name}",
                returnType: type,
                parameterTypes: [typeof(object[]), type],
                m: typeof(SaveDataCloner).Module,
                skipVisibility: true)
            {
                InitLocals = false
            };

            var il = dm.GetILGenerator();
            var nonNullLabel = il.DefineLabel();
            // if (source is null) return null;
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue_S, nonNullLabel);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(nonNullLabel);
            // var copy = (T)source.MemberwiseClone();
            var copyLocal = il.DeclareLocal(type);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Call, MemberwiseCloneMethod);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Stloc, copyLocal);

            // Straight-line null checks with single local; non-null cloning placed out-of-line so sparse
            // types like OperationRecord (160+ fields, ~99% null) stay register-allocated with zero taken branches.
            var cloneLabels = new Label[fieldsToClone.Count];
            var resumeLabels = new Label[fieldsToClone.Count];
            for (var i = 0; i < fieldsToClone.Count; i++)
            {
                cloneLabels[i] = il.DefineLabel();
                resumeLabels[i] = il.DefineLabel();
                il.Emit(OpCodes.Ldloc, copyLocal);
                il.Emit(OpCodes.Ldfld, fieldsToClone[i]);
                il.Emit(OpCodes.Brtrue, cloneLabels[i]);
                il.MarkLabel(resumeLabels[i]);
            }

            il.Emit(OpCodes.Ldloc, copyLocal);
            il.Emit(OpCodes.Ret);

            for (var i = 0; i < fieldsToClone.Count; i++)
            {
                var field = fieldsToClone[i];
                var ft = field.FieldType;
                il.MarkLabel(cloneLabels[i]);
                il.Emit(OpCodes.Ldloc, copyLocal);
                if (fieldSlotIndices[i] == -1)
                {
                    il.Emit(OpCodes.Ldloc, copyLocal);
                    il.Emit(OpCodes.Ldfld, field);
                    il.Emit(OpCodes.Call, CloneBytesMethod);
                }
                else
                {
                    var fieldSlotType = typeof(CloneSlot<>).MakeGenericType(ft);
                    var invokeField = fieldSlotType.GetField("Invoke")!;
                    var invokeMethod = invokeField.FieldType.GetMethod("Invoke")!;

                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldc_I4, fieldSlotIndices[i]);
                    il.Emit(OpCodes.Ldelem_Ref);
                    il.Emit(OpCodes.Castclass, fieldSlotType);
                    il.Emit(OpCodes.Ldfld, invokeField);
                    il.Emit(OpCodes.Ldloc, copyLocal);
                    il.Emit(OpCodes.Ldfld, field);
                    il.Emit(OpCodes.Callvirt, invokeMethod);
                }
                il.Emit(OpCodes.Stfld, field);
                il.Emit(OpCodes.Br, resumeLabels[i]);
            }

            var compiled = dm.CreateDelegate(typeof(Func<,>).MakeGenericType(type, type), slotsArray);
            slotType.GetField("Invoke")!.SetValue(selfSlot, compiled);
            return Cache(type, compiled);
        }

        private Delegate Cache(Type type, Delegate del)
        {
            _cloners[type] = del;
            if (_slots.TryGetValue(type, out var slot))
                slot.GetType().GetField("Invoke")!.SetValue(slot, del);
            return del;
        }

        private static Delegate MakeIdentity(Type type) =>
            typeof(ClonerEngine).GetMethod(nameof(Identity), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(type).CreateDelegate(typeof(Func<,>).MakeGenericType(type, type));

        private static T Identity<T>(T value) => value;

        private static T? CloneProto<T>(T? source) where T : class, IDeepCloneable<T> =>
            source is null ? null : source.Clone();

        private static T[]? CloneImmutableArray<T>(T[]? source)
        {
            if (source is null) return null;
            if (source.Length == 0) return Array.Empty<T>();
            var copy = new T[source.Length];
            Array.Copy(source, copy, source.Length);
            return copy;
        }

        private static Func<T[]?, T[]?> CreateMutableArrayCloner<T>(Func<T, T> elemCloner) => source =>
        {
            if (source is null) return null;
            if (source.Length == 0) return Array.Empty<T>();
            var copy = new T[source.Length];
            for (var i = 0; i < source.Length; i++)
            {
                var item = source[i];
                copy[i] = item is null ? default! : elemCloner(item);
            }
            return copy;
        };

        private static List<T>? CloneImmutableList<T>(List<T>? source) =>
            source is null ? null : new List<T>(source);

        private static Func<List<T>?, List<T>?> CreateMutableListCloner<T>(Func<T, T> elemCloner) => source =>
        {
            if (source is null) return null;
            var count = source.Count;
            var copy = new List<T>(count);
            for (var i = 0; i < count; i++)
            {
                var item = source[i];
                copy.Add(item is null ? default! : elemCloner(item));
            }
            return copy;
        };

        private static HashSet<T>? CloneImmutableHashSet<T>(HashSet<T>? source) =>
            source is null ? null : new HashSet<T>(source, source.Comparer);

        private static Func<HashSet<T>?, HashSet<T>?> CreateMutableHashSetCloner<T>(Func<T, T> elemCloner) => source =>
        {
            if (source is null) return null;
            var copy = new HashSet<T>(source.Count, source.Comparer);
            foreach (var item in source) copy.Add(item is null ? default! : elemCloner(item));
            return copy;
        };

        private static Dictionary<TKey, TValue>? CloneImmutableDictionary<TKey, TValue>(Dictionary<TKey, TValue>? source)
            where TKey : notnull =>
            source is null ? null : new Dictionary<TKey, TValue>(source, source.Comparer);

        private static Func<Dictionary<TKey, TValue>?, Dictionary<TKey, TValue>?> CreateImmutableKeyDictionaryCloner<TKey, TValue>(
            Func<TValue, TValue> valueCloner) where TKey : notnull => source =>
        {
            if (source is null) return null;
            var copy = new Dictionary<TKey, TValue>(source.Count, source.Comparer);
            foreach (var kv in source)
            {
                var v = kv.Value;
                copy.Add(kv.Key, v is null ? default! : valueCloner(v));
            }
            return copy;
        };

        private static Func<Dictionary<TKey, TValue>?, Dictionary<TKey, TValue>?> CreateGeneralDictionaryCloner<TKey, TValue>(
            Func<TKey, TKey> keyCloner, Func<TValue, TValue> valueCloner) where TKey : notnull => source =>
        {
            if (source is null) return null;
            var copy = new Dictionary<TKey, TValue>(source.Count, source.Comparer);
            foreach (var kv in source)
            {
                var v = kv.Value;
                copy.Add(keyCloner(kv.Key), v is null ? default! : valueCloner(v));
            }
            return copy;
        };

        private static Func<IReadOnlyList<T>?, IReadOnlyList<T>?> CreateReadOnlyListCloner<T>(
            Func<T[]?, T[]?> arrayCloner, Func<List<T>?, List<T>?> listCloner, Func<T, T>? elemCloner) => source =>
        {
            if (source is null) return null;
            if (source is T[] arr) return arrayCloner(arr);
            if (source is List<T> list) return listCloner(list);
            var count = source.Count;
            if (count == 0) return Array.Empty<T>();
            var copy = new T[count];
            if (elemCloner is null)
            {
                for (var i = 0; i < count; i++) copy[i] = source[i];
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    var item = source[i];
                    copy[i] = item is null ? default! : elemCloner(item);
                }
            }
            return copy;
        };

        private static Func<IReadOnlyDictionary<TKey, TValue>?, IReadOnlyDictionary<TKey, TValue>?> CreateReadOnlyDictionaryCloner<TKey, TValue>(
            Func<Dictionary<TKey, TValue>?, Dictionary<TKey, TValue>?> dictCloner,
            Func<TKey, TKey>? keyCloner, Func<TValue, TValue>? valueCloner) where TKey : notnull => source =>
        {
            if (source is null) return null;
            if (source is Dictionary<TKey, TValue> dict) return dictCloner(dict);
            IEqualityComparer<TKey>? comparer = typeof(TKey) == typeof(string)
                ? (IEqualityComparer<TKey>)(object)StringComparer.Ordinal
                : null;
            var copy = new Dictionary<TKey, TValue>(source.Count, comparer);
            foreach (var kv in source)
            {
                var k = keyCloner is null ? kv.Key : keyCloner(kv.Key);
                var v = kv.Value;
                copy.Add(k, v is null ? default! : (valueCloner is null ? v : valueCloner(v)));
            }
            return copy;
        };
    }

    private sealed class EqualSlot<T>
    {
        public Func<T, T, bool> Invoke = null!;
    }

    // Compiles exact JSON-equivalent structural equality predicates for OperationRecord and its nested types.
    // Zero false positives: byte[] and draft-immutable records use ReferenceEquals (returning false on any
    // replaced blob/record so ValidateCommit falls back to full SHA-256), and collections enforce exact order.
    private sealed class EqualityEngine
    {
        private readonly object _compileGate = new();
        private readonly ConcurrentDictionary<Type, Delegate> _comparers = new();
        private readonly Dictionary<Type, object> _slots = new();

        internal Func<T, T, bool> GetComparer<T>() => (Func<T, T, bool>)GetOrCompile(typeof(T));

        internal Delegate GetOrCompile(Type type)
        {
            if (_comparers.TryGetValue(type, out var existing)) return existing;
            lock (_compileGate)
            {
                if (_comparers.TryGetValue(type, out existing)) return existing;
                return CompileLocked(type);
            }
        }

        private object GetOrCreateSlotLocked(Type type)
        {
            if (_slots.TryGetValue(type, out var existing)) return existing;
            var slotType = typeof(EqualSlot<>).MakeGenericType(type);
            var slot = Activator.CreateInstance(slotType)!;
            _slots[type] = slot;
            if (_comparers.TryGetValue(type, out var compiled))
                slotType.GetField("Invoke")!.SetValue(slot, compiled);
            else
            {
                var built = CompileLocked(type);
                slotType.GetField("Invoke")!.SetValue(slot, built);
            }
            return slot;
        }

        private Delegate CompileLocked(Type type)
        {
            if (_comparers.TryGetValue(type, out var existing)) return existing;

            if (type == typeof(string))
                return Cache(type, (Func<string?, string?, bool>)StringsEqualOrdinal);
            if (type == typeof(byte[]) || type == typeof(FormationReceiptAuthority))
            {
                var del = typeof(EqualityEngine).GetMethod(nameof(RefEqual), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(type).CreateDelegate(typeof(Func<,,>).MakeGenericType(type, type, typeof(bool)));
                return Cache(type, del);
            }
            if (type == typeof(double))
                return Cache(type, (Func<double, double, bool>)DoubleBitsEqual);
            if (type == typeof(float))
                return Cache(type, (Func<float, float, bool>)FloatBitsEqual);
            if (type == typeof(decimal))
                return Cache(type, (Func<decimal, decimal, bool>)DecimalBitsEqual);
            if (type == typeof(DateTime))
                return Cache(type, (Func<DateTime, DateTime, bool>)DateTimeExactEqual);
            if (type == typeof(DateTimeOffset))
                return Cache(type, (Func<DateTimeOffset, DateTimeOffset, bool>)DateTimeOffsetExactEqual);

            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                var inner = CompileLocked(underlying);
                var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateNullableComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(underlying).Invoke(null, [inner])!;
                return Cache(type, del);
            }

            if (type.IsPrimitive || type.IsEnum || type == typeof(Guid) ||
                type == typeof(DateOnly) || type == typeof(TimeOnly) || type == typeof(TimeSpan))
            {
                var del = typeof(EqualityEngine).GetMethod(nameof(DefaultValueEqual), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(type).CreateDelegate(typeof(Func<,,>).MakeGenericType(type, type, typeof(bool)));
                return Cache(type, del);
            }

            if (type.IsArray)
            {
                if (!type.IsSZArray) throw new NotSupportedException($"Non-SZ array unsupported in equality: {type.FullName}");
                var elem = type.GetElementType()!;
                var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateArrayComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                return Cache(type, del);
            }

            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                var args = type.GetGenericArguments();
                if (def == typeof(List<>))
                {
                    var elem = args[0];
                    var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateListComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                    return Cache(type, del);
                }
                if (def == typeof(HashSet<>))
                {
                    var elem = args[0];
                    var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateHashSetComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                    return Cache(type, del);
                }
                if (def == typeof(Dictionary<,>))
                {
                    var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateDictionaryComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(args[0], args[1]).Invoke(null, [CompileLocked(args[0]), CompileLocked(args[1])])!;
                    return Cache(type, del);
                }
                if (def == typeof(IReadOnlyList<>))
                {
                    var elem = args[0];
                    var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateReadOnlyListComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(elem).Invoke(null, [CompileLocked(elem)])!;
                    return Cache(type, del);
                }
                if (def == typeof(IReadOnlyDictionary<,>))
                {
                    var del = (Delegate)typeof(EqualityEngine).GetMethod(nameof(CreateReadOnlyDictionaryComparer), BindingFlags.Static | BindingFlags.NonPublic)!
                        .MakeGenericMethod(args[0], args[1]).Invoke(null, [CompileLocked(args[0]), CompileLocked(args[1])])!;
                    return Cache(type, del);
                }
            }

            if (typeof(IMessage).IsAssignableFrom(type))
            {
                var del = typeof(EqualityEngine).GetMethod(nameof(ProtoEqual), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(type).CreateDelegate(typeof(Func<,,>).MakeGenericType(type, type, typeof(bool)));
                return Cache(type, del);
            }

            if (type.Assembly != ServerAssembly || type.IsInterface || type.IsAbstract || (type.IsClass && !type.IsSealed) || type.IsValueType)
                throw new NotSupportedException($"EqualityEngine does not support type: {type.FullName}");

            // Deeply immutable draft types are shared by reference by CloneDraft; ReferenceEquals is O(1) and sound.
            if (DraftEngine.IsDeeplyImmutable(type))
            {
                var del = typeof(EqualityEngine).GetMethod(nameof(RefEqual), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(type).CreateDelegate(typeof(Func<,,>).MakeGenericType(type, type, typeof(bool)));
                return Cache(type, del);
            }

            return CompileSealedClassComparerLocked(type);
        }

        private Delegate CompileSealedClassComparerLocked(Type type)
        {
            var slotType = typeof(EqualSlot<>).MakeGenericType(type);
            if (!_slots.TryGetValue(type, out var selfSlot))
            {
                selfSlot = Activator.CreateInstance(slotType)!;
                _slots[type] = selfSlot;
            }

            var fields = GetAllInstanceFields(type);
            var childSlots = new List<object>();
            var fieldSlotIndices = new int[fields.Count];
            for (var i = 0; i < fields.Count; i++)
            {
                var ft = fields[i].FieldType;
                if (IsDirectInlineField(ft))
                {
                    fieldSlotIndices[i] = -1;
                }
                else
                {
                    fieldSlotIndices[i] = childSlots.Count;
                    childSlots.Add(GetOrCreateSlotLocked(ft));
                }
            }

            var slotsArray = childSlots.ToArray();
            var dm = new DynamicMethod(
                name: $"Equal_{type.Name}",
                returnType: typeof(bool),
                parameterTypes: [typeof(object[]), type, type],
                m: typeof(SaveDataCloner).Module,
                skipVisibility: true)
            {
                InitLocals = false
            };

            var il = dm.GetILGenerator();
            var returnTrue = il.DefineLabel();
            var returnFalse = il.DefineLabel();
            var coldBlocks = new List<Action>();

            // if (ReferenceEquals(left, right)) return true;
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Beq, returnTrue);

            // if (left is null || right is null) return false;
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brfalse, returnFalse);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Brfalse, returnFalse);

            for (var i = 0; i < fields.Count; i++)
            {
                var field = fields[i];
                var ft = field.FieldType;

                if (fieldSlotIndices[i] == -1)
                {
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldfld, field);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Ldfld, field);
                    if (ft == typeof(string))
                    {
                        var checkString = il.DefineLabel();
                        var nextString = il.DefineLabel();
                        il.Emit(OpCodes.Bne_Un, checkString);
                        il.MarkLabel(nextString);
                        var capturedField = field;
                        coldBlocks.Add(() =>
                        {
                            il.MarkLabel(checkString);
                            il.Emit(OpCodes.Ldarg_1);
                            il.Emit(OpCodes.Ldfld, capturedField);
                            il.Emit(OpCodes.Ldarg_2);
                            il.Emit(OpCodes.Ldfld, capturedField);
                            il.Emit(OpCodes.Call, StringEqualsOrdinalMethod);
                            il.Emit(OpCodes.Brfalse, returnFalse);
                            il.Emit(OpCodes.Br, nextString);
                        });
                    }
                    else if (ft == typeof(double))
                    {
                        il.Emit(OpCodes.Call, DoubleBitsEqualMethod);
                        il.Emit(OpCodes.Brfalse, returnFalse);
                    }
                    else if (ft == typeof(float))
                    {
                        il.Emit(OpCodes.Call, FloatBitsEqualMethod);
                        il.Emit(OpCodes.Brfalse, returnFalse);
                    }
                    else if (ft == typeof(decimal))
                    {
                        il.Emit(OpCodes.Call, DecimalBitsEqualMethod);
                        il.Emit(OpCodes.Brfalse, returnFalse);
                    }
                    else if (ft == typeof(DateTime))
                    {
                        il.Emit(OpCodes.Call, DateTimeExactEqualMethod);
                        il.Emit(OpCodes.Brfalse, returnFalse);
                    }
                    else if (ft == typeof(DateTimeOffset))
                    {
                        il.Emit(OpCodes.Call, DateTimeOffsetExactEqualMethod);
                        il.Emit(OpCodes.Brfalse, returnFalse);
                    }
                    else
                    {
                        // Reference types (byte[], FormationReceiptAuthority, deeply-immutable draft records)
                        // and primitive integral/bool/char/enum all compare directly via bne.un.
                        il.Emit(OpCodes.Bne_Un, returnFalse);
                    }
                }
                else
                {
                    var fieldSlotType = typeof(EqualSlot<>).MakeGenericType(ft);
                    var invokeField = fieldSlotType.GetField("Invoke")!;
                    var invokeMethod = invokeField.FieldType.GetMethod("Invoke")!;

                    if (!ft.IsValueType)
                    {
                        // Zero-local fast path: if both refs are identical (e.g. both null), fall through inline.
                        var checkRef = il.DefineLabel();
                        var nextField = il.DefineLabel();
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Bne_Un, checkRef);
                        il.MarkLabel(nextField);

                        var capturedField = field;
                        var slotIdx = fieldSlotIndices[i];
                        coldBlocks.Add(() =>
                        {
                            il.MarkLabel(checkRef);
                            il.Emit(OpCodes.Ldarg_1);
                            il.Emit(OpCodes.Ldfld, capturedField);
                            il.Emit(OpCodes.Brfalse, returnFalse);
                            il.Emit(OpCodes.Ldarg_2);
                            il.Emit(OpCodes.Ldfld, capturedField);
                            il.Emit(OpCodes.Brfalse, returnFalse);

                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Ldc_I4, slotIdx);
                            il.Emit(OpCodes.Ldelem_Ref);
                            il.Emit(OpCodes.Castclass, fieldSlotType);
                            il.Emit(OpCodes.Ldfld, invokeField);
                            il.Emit(OpCodes.Ldarg_1);
                            il.Emit(OpCodes.Ldfld, capturedField);
                            il.Emit(OpCodes.Ldarg_2);
                            il.Emit(OpCodes.Ldfld, capturedField);
                            il.Emit(OpCodes.Callvirt, invokeMethod);
                            il.Emit(OpCodes.Brfalse, returnFalse);
                            il.Emit(OpCodes.Br, nextField);
                        });
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Ldc_I4, fieldSlotIndices[i]);
                        il.Emit(OpCodes.Ldelem_Ref);
                        il.Emit(OpCodes.Castclass, fieldSlotType);
                        il.Emit(OpCodes.Ldfld, invokeField);
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldfld, field);
                        il.Emit(OpCodes.Callvirt, invokeMethod);
                        il.Emit(OpCodes.Brfalse, returnFalse);
                    }
                }
            }

            il.MarkLabel(returnTrue);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(returnFalse);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            foreach (var emitCold in coldBlocks)
                emitCold();

            var compiled = dm.CreateDelegate(typeof(Func<,,>).MakeGenericType(type, type, typeof(bool)), slotsArray);
            slotType.GetField("Invoke")!.SetValue(selfSlot, compiled);
            return Cache(type, compiled);
        }

        private static bool IsDirectInlineField(Type ft)
        {
            if (ft == typeof(string) || ft == typeof(byte[]) || ft == typeof(FormationReceiptAuthority) ||
                ft == typeof(double) || ft == typeof(float) || ft == typeof(decimal) ||
                ft == typeof(DateTime) || ft == typeof(DateTimeOffset))
                return true;
            if (ft.IsPrimitive || ft.IsEnum) return true;
            if (!ft.IsValueType && ft.Assembly == ServerAssembly && ft.IsSealed && DraftEngine.IsDeeplyImmutable(ft))
                return true;
            return false;
        }

        private Delegate Cache(Type type, Delegate del)
        {
            _comparers[type] = del;
            if (_slots.TryGetValue(type, out var slot))
                slot.GetType().GetField("Invoke")!.SetValue(slot, del);
            return del;
        }

        private static bool RefEqual<T>(T? left, T? right) where T : class => ReferenceEquals(left, right);
        private static bool DefaultValueEqual<T>(T left, T right) => EqualityComparer<T>.Default.Equals(left, right);
        private static bool ProtoEqual<T>(T? left, T? right) where T : class, IMessage =>
            ReferenceEquals(left, right) || (left is not null && right is not null && left.Equals(right));

        private static Func<T?, T?, bool> CreateNullableComparer<T>(Func<T, T, bool> inner) where T : struct =>
            (left, right) => left is { } l ? right is { } r && inner(l, r) : !right.HasValue;

        private static Func<T[]?, T[]?, bool> CreateArrayComparer<T>(Func<T, T, bool> elemEq) => (left, right) =>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Length != right.Length) return false;
            for (var i = 0; i < left.Length; i++)
                if (!elemEq(left[i], right[i])) return false;
            return true;
        };

        private static Func<List<T>?, List<T>?, bool> CreateListComparer<T>(Func<T, T, bool> elemEq) => (left, right) =>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Count != right.Count) return false;
            for (var i = 0; i < left.Count; i++)
                if (!elemEq(left[i], right[i])) return false;
            return true;
        };

        private static Func<HashSet<T>?, HashSet<T>?, bool> CreateHashSetComparer<T>(Func<T, T, bool> elemEq) => (left, right) =>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Count != right.Count) return false;
            using var e1 = left.GetEnumerator();
            using var e2 = right.GetEnumerator();
            while (e1.MoveNext())
            {
                if (!e2.MoveNext() || !elemEq(e1.Current, e2.Current)) return false;
            }
            return !e2.MoveNext();
        };

        private static Func<Dictionary<TKey, TValue>?, Dictionary<TKey, TValue>?, bool> CreateDictionaryComparer<TKey, TValue>(
            Func<TKey, TKey, bool> keyEq, Func<TValue, TValue, bool> valEq) where TKey : notnull => (left, right) =>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Count != right.Count) return false;
            using var e1 = left.GetEnumerator();
            using var e2 = right.GetEnumerator();
            while (e1.MoveNext())
            {
                if (!e2.MoveNext() || !keyEq(e1.Current.Key, e2.Current.Key) || !valEq(e1.Current.Value, e2.Current.Value))
                    return false;
            }
            return !e2.MoveNext();
        };

        private static Func<IReadOnlyList<T>?, IReadOnlyList<T>?, bool> CreateReadOnlyListComparer<T>(Func<T, T, bool> elemEq) => (left, right) =>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Count != right.Count) return false;
            for (var i = 0; i < left.Count; i++)
                if (!elemEq(left[i], right[i])) return false;
            return true;
        };

        private static Func<IReadOnlyDictionary<TKey, TValue>?, IReadOnlyDictionary<TKey, TValue>?, bool> CreateReadOnlyDictionaryComparer<TKey, TValue>(
            Func<TKey, TKey, bool> keyEq, Func<TValue, TValue, bool> valEq) where TKey : notnull => (left, right) =>
        {
            if (ReferenceEquals(left, right)) return true;
            if (left is null || right is null || left.Count != right.Count) return false;
            using var e1 = left.GetEnumerator();
            using var e2 = right.GetEnumerator();
            while (e1.MoveNext())
            {
                if (!e2.MoveNext() || !keyEq(e1.Current.Key, e2.Current.Key) || !valEq(e1.Current.Value, e2.Current.Value))
                    return false;
            }
            return !e2.MoveNext();
        };
    }
}
