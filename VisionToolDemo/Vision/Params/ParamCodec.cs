using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 参数编解码：<c>int[] + string[]</c>（持久化/兼容通道） ↔ <c>ITaskParams</c>（强类型书写方式）。
    ///
    /// 三条硬规则（都是现场踩过的坑，不是洁癖）：
    ///   1. **值必须夹取到 [Min,Max]**：老配方里可能存着历史范围的越界值（例如早期阈值上限 200，
    ///      后来放宽到 255），直接喂给算法会越界读堆或产生毫无意义的图；夹取是"能跑且结果可解释"的下限。
    ///   2. **ForceOdd 槽位必须是奇数**：核大小填偶数在 OpenCV 里不是报错，而是**锚点偏移半个像素**——
    ///      检测框整体偏 0.5px，人眼看不出来，量出来的尺寸却系统性偏了一点。
    ///   3. **文本槽位的整数位置一律为 0**：文本不进 int[]，只走 string[]，避免"文本被当成数字"。
    ///
    /// 反射顺序：record 的位置参数会生成同名属性，按 <c>MetadataToken</c> 排序即声明顺序；
    /// 属性顺序被缓存在 <see cref="ConcurrentDictionary{TKey,TValue}"/> 里（每个类型只反射一次）。
    /// </summary>
    public static class ParamCodec
    {
        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> PropCache = new();

        /// <summary>
        /// 清空类型缓存。正常运行不需要调用；存在它的两个真实场景：
        /// 测试要验证"新类型的首次反射路径"、以及未来若做参数类型的动态加载/热重载（旧类型会被卸载，
        /// 缓存里留着它的 PropertyInfo 会把类型钉在内存里）。
        /// </summary>
        public static void ClearCache() => PropCache.Clear();

        /// <summary>读一个算子的槽位布局（P2 写 record 时的唯一对照表）</summary>
        public static ParamSlot[] DescribeLayout(IVisionTask task)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            TaskParamDesc[] descs = task.ParamDescriptions ?? Array.Empty<TaskParamDesc>();
            var slots = new ParamSlot[descs.Length];
            for (int i = 0; i < descs.Length; i++)
            {
                TaskParamDesc d = descs[i];
                slots[i] = new ParamSlot
                {
                    Index = i,
                    Name = d.ParamName ?? "",
                    IsText = d.TextDefault != null,
                    Min = d.Min,
                    Max = d.Max,
                    DefaultValue = d.DefaultValue,
                    ForceOdd = d.ForceOdd,
                };
            }
            return slots;
        }

        /// <summary>取算子声明里的默认参数（界面第一次选中该算子时滑条的位置）</summary>
        public static int[] DefaultValues(IVisionTask task)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            return (task.ParamDescriptions ?? Array.Empty<TaskParamDesc>())
                .Select(d => d.DefaultValue).ToArray();
        }

        /// <summary>强类型参数 → 持久化 int[]（含夹取与奇数纠正）</summary>
        public static int[] ToValues(IVisionTask task, ITaskParams p)
        {
            if (task == null) throw new ArgumentNullException(nameof(task));
            if (p == null) throw new ArgumentNullException(nameof(p));

            ParamSlot[] slots = DescribeLayout(task);
            if (p is ArrayParams bag)
                return Normalize(slots, bag.Values ?? Array.Empty<int>());

            PropertyInfo[] props = PropertiesOf(p.GetType());
            if (props.Length != slots.Length)
                throw new InvalidOperationException(string.Format(
                    "参数形状不符：算子「{0}」声明 {1} 个参数，{2} 有 {3} 个字段。字段顺序必须与 ParamDescriptions 槽位一一对应。",
                    task.TaskName, slots.Length, p.GetType().Name, props.Length));

            var values = new int[slots.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                object raw = props[i].GetValue(p);
                values[i] = slots[i].IsText ? 0 : ToInt(raw);
            }
            return Normalize(slots, values);
        }

        /// <summary>强类型参数 → 文本数组（长度 = 槽位数，非文本槽位为 null）</summary>
        public static string[] ToTexts(IVisionTask task, ITaskParams p)
        {
            if (p is ArrayParams bag) return (string[])bag.Texts?.Clone();

            ParamSlot[] slots = DescribeLayout(task);
            PropertyInfo[] props = PropertiesOf(p.GetType());
            var texts = new string[slots.Length];
            if (props.Length != slots.Length) return texts;
            for (int i = 0; i < slots.Length; i++)
                if (slots[i].IsText)
                    texts[i] = props[i].GetValue(p) as string ?? "";
            return texts;
        }

        /// <summary>持久化 int[] + string[] → 强类型参数</summary>
        public static T FromValues<T>(IVisionTask task, int[] values, string[] texts = null)
            where T : ITaskParams
        {
            if (task == null) throw new ArgumentNullException(nameof(task));

            if (typeof(T) == typeof(ArrayParams))
            {
                // 通用袋：不走反射，原样带走（旧配方读回来的最快路径）
                var a = new ArrayParams
                {
                    Values = (int[])(values ?? Array.Empty<int>()).Clone(),
                    Texts = texts == null ? null : (string[])texts.Clone(),
                };
                return (T)(object)a;
            }

            ParamSlot[] slots = DescribeLayout(task);
            PropertyInfo[] props = PropertiesOf(typeof(T));
            if (props.Length != slots.Length)
                throw new InvalidOperationException(string.Format(
                    "参数形状不符：算子「{0}」声明 {1} 个参数，{2} 有 {3} 个字段。",
                    task.TaskName, slots.Length, typeof(T).Name, props.Length));

            int[] normalized = Normalize(slots, values ?? Array.Empty<int>());
            T bag = (T)Instantiate(typeof(T), props, slots, normalized, texts);
            for (int i = 0; i < slots.Length; i++)
            {
                PropertyInfo prop = props[i];
                if (!prop.CanWrite)
                    throw new InvalidOperationException(string.Format(
                        "{0}.{1} 不可写（record 必须用 init 或 set）", typeof(T).Name, prop.Name));

                if (slots[i].IsText)
                {
                    prop.SetValue(bag, texts != null && i < texts.Length ? (texts[i] ?? "") : "");
                    continue;
                }

                object v = ConvertTo(prop.PropertyType, normalized[i]);
                if (v == null)
                    throw new InvalidOperationException(string.Format(
                        "{0}.{1} 类型 {2} 不支持：参数槽位只支持 int/long/double/bool/string（文本槽位）。",
                        typeof(T).Name, prop.Name, prop.PropertyType.Name));
                prop.SetValue(bag, v);
            }
            return bag;
        }

        /// <summary>校验一个 record 是否与算子槽位对得上（P2 加 record 后跑一遍，开发期就暴露）</summary>
        public static string[] ValidateShape(IVisionTask task, Type paramType)
        {
            var errors = new List<string>();
            ParamSlot[] slots = DescribeLayout(task);
            PropertyInfo[] props = PropertiesOf(paramType);

            if (props.Length != slots.Length)
            {
                errors.Add(string.Format("{0}: 字段 {1} 个，算子「{2}」声明 {3} 个参数",
                    paramType.Name, props.Length, task.TaskName, slots.Length));
                return errors.ToArray();
            }

            for (int i = 0; i < slots.Length; i++)
            {
                Type t = props[i].PropertyType;
                if (!props[i].CanWrite)
                    errors.Add(string.Format("{0}.{1} 不可写", paramType.Name, props[i].Name));

                if (slots[i].IsText)
                {
                    if (t != typeof(string))
                        errors.Add(string.Format("{0}.{1} 对应槽位 {2}「{3}」是文本槽位，字段类型应为 string（现在 {4}）",
                            paramType.Name, props[i].Name, i, slots[i].Name, t.Name));
                }
                else if (ConvertTo(t, slots[i].DefaultValue) == null)
                {
                    errors.Add(string.Format("{0}.{1} 类型 {2} 不支持数字槽位", paramType.Name, props[i].Name, t.Name));
                }
            }
            return errors.ToArray();
        }

        /// <summary>夹取到 [Min,Max]，ForceOdd 槽位取奇数（优先 +1，越上限则 -1）</summary>
        public static int[] Normalize(ParamSlot[] slots, int[] values)
        {
            if (slots == null) return Array.Empty<int>();
            var result = new int[slots.Length];
            for (int i = 0; i < slots.Length; i++)
            {
                int v = values != null && i < values.Length ? values[i] : slots[i].DefaultValue;
                if (slots[i].IsText) { result[i] = 0; continue; }

                int min = Math.Min(slots[i].Min, slots[i].Max);
                int max = Math.Max(slots[i].Min, slots[i].Max);
                if (v < min) v = min;
                if (v > max) v = max;

                if (slots[i].ForceOdd && v % 2 == 0)
                {
                    // 只有 1 是合法奇数；否则优先往上取（+1 越界时往下取 -1，仍越界就取 1）
                    if (v + 1 <= max) v += 1;
                    else if (v - 1 >= min) v -= 1;
                    else v = 1;
                }
                result[i] = v;
            }
            return result;
        }

        /// <summary>
        /// 造一个参数对象的实例。
        ///
        /// record 的位置参数**没有无参构造函数**（`new()` 约束会直接编译不过），
        /// 所以先找"参数个数与槽位数相同"的构造函数按顺序传值；找不到再退回无参构造 + 逐属性赋值。
        /// 两条路都失败才抛异常 —— 这时是 record 写错了形状，必须在开发期暴露。
        /// </summary>
        private static object Instantiate(Type type, PropertyInfo[] props, ParamSlot[] slots,
                                           int[] normalized, string[] texts)
        {
            ConstructorInfo ctor = type.GetConstructors()
                .FirstOrDefault(c => c.GetParameters().Length == slots.Length);
            if (ctor != null)
            {
                ParameterInfo[] ps = ctor.GetParameters();
                var args = new object[ps.Length];
                for (int i = 0; i < ps.Length; i++)
                {
                    bool text = slots[i].IsText;
                    if (text)
                    {
                        args[i] = texts != null && i < texts.Length ? (texts[i] ?? "") : "";
                        if (ps[i].ParameterType != typeof(string)) args[i] = ConvertTo(ps[i].ParameterType, 0);
                    }
                    else
                    {
                        args[i] = ConvertTo(ps[i].ParameterType, normalized[i]);
                        if (args[i] == null)
                            throw new InvalidOperationException(string.Format(
                                "{0} 构造参数 {1} 类型 {2} 不支持数字槽位。",
                                type.Name, ps[i].Name, ps[i].ParameterType.Name));
                    }
                }
                return ctor.Invoke(args);
            }

            try
            {
                return Activator.CreateInstance(type);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(string.Format(
                    "{0} 既没有 {1} 参构造函数也没有无参构造函数，无法从持久化值恢复。",
                    type.Name, slots.Length), ex);
            }
        }

        private static PropertyInfo[] PropertiesOf(Type type) =>
            PropCache.GetOrAdd(type, t => t
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.MetadataToken)
                .ToArray());

        private static int ToInt(object raw)
        {
            if (raw == null) return 0;
            try
            {
                return Convert.ToInt32(raw, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                return 0;   // 文本/无法转换的字段在数字槽位按 0 处理，随后会被夹取
            }
        }

        /// <summary>把整数槽位值转成目标字段类型；不支持的类型返回 null</summary>
        private static object ConvertTo(Type type, int value)
        {
            if (type == typeof(int)) return value;
            if (type == typeof(long)) return (long)value;
            if (type == typeof(double)) return (double)value;
            if (type == typeof(float)) return (float)value;
            if (type == typeof(bool)) return value != 0;
            if (type == typeof(string)) return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Type nullable = Nullable.GetUnderlyingType(type);
            if (nullable != null) return ConvertTo(nullable, value);
            return null;
        }
    }
}
