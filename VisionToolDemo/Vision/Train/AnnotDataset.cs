using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using VisionToolDemo.Vision;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 标注数据集：内存里的标注框列表 + 标注.json 的读写 + 标签池。
    ///
    /// 从 TrainPage 的 code-behind 里抽出来的纯数据层（原来 LoadAnnotItems / SaveAnnotNow /
    /// 增删 / 标签池都长在界面类里）。抽出来之后：
    ///  - ViewModel 只调这些方法，不再碰 JSON 与文件；
    ///  - 可单测（读写格式、按图过滤、删除后重排、标签池去重）。
    ///
    /// 文件格式保持不变（vision-annotations-v1），与历史训练集兼容：
    /// { "format": "...", "items": [ { "image": "a.jpg", "x":1,"y":2,"w":3,"h":4,"label":"张三" } ] }
    /// </summary>
    public sealed class AnnotDataset
    {
        /// <summary>标注文件名（固定放在训练集目录内）</summary>
        public const string FileName = "标注.json";

        private readonly List<AnnotBox> _items = new();

        /// <summary>全部标注框（跨图片）</summary>
        public IReadOnlyList<AnnotBox> Items => _items;

        public int Count => _items.Count;

        /// <summary>标签池（历史标签，下拉候选；去重、顺序稳定）</summary>
        public List<string> LabelPool { get; } = new();

        /// <summary>某张图片的标注框（顺序 = 列表顺序 = 图上下标）</summary>
        public List<AnnotBox> ForImage(string image)
            => _items.Where(a => a.Image == image).ToList();

        /// <summary>该图片是否已有标注（切图自动保存用：没有就不写文件）</summary>
        public bool HasAnyForImage(string image) => _items.Any(a => a.Image == image);

        public void Clear() => _items.Clear();

        /// <summary>加一条（标签非空才入池）</summary>
        public void Add(AnnotBox box)
        {
            if (box == null) return;
            _items.Add(box);
            AddLabel(box.Label);
        }

        public bool Remove(AnnotBox box) => _items.Remove(box);

        /// <summary>标签入池（去重，空标签忽略）</summary>
        public void AddLabel(string label)
        {
            if (string.IsNullOrWhiteSpace(label)) return;
            if (!LabelPool.Contains(label)) LabelPool.Add(label);
        }

        /// <summary>
        /// 从目录里的 标注.json 载入（覆盖内存）。返回 null=成功（含"文件不存在"），否则为错误描述。
        /// 文件损坏时不抛异常、保持空态——用户还能重新标，不会因为一个坏文件就打不开页面。
        /// </summary>
        public string Load(string dir)
        {
            _items.Clear();
            if (string.IsNullOrWhiteSpace(dir)) return null;
            string path = Path.Combine(dir, FileName);
            if (!File.Exists(path)) return null;
            try
            {
                JObject root = JObject.Parse(File.ReadAllText(path));
                if (root["items"] is not JArray arr) return null;
                foreach (JToken t in arr)
                {
                    string img = t["image"]?.ToString() ?? "";
                    int x = (int)(t["x"] ?? 0), y = (int)(t["y"] ?? 0);
                    int w = (int)(t["w"] ?? 0), h = (int)(t["h"] ?? 0);
                    string label = t["label"]?.ToString() ?? "";
                    if (img.Length > 0 && w > 0 && h > 0)
                    {
                        _items.Add(new AnnotBox(img, x, y, w, h, label));
                        AddLabel(label);
                    }
                }
                return null;
            }
            catch (Exception ex)
            {
                // 标注文件损坏：保持空态可重新标注，但要把原因告诉调用方（日志里要留痕）
                return "标注.json 解析失败（已按空态处理）：" + ex.Message;
            }
        }

        /// <summary>
        /// 写入目录里的 标注.json。覆盖前留 .bak；用 SafeFile 原子写
        /// （标注是人工一小时一小时标出来的，写一半就整份作废是现场最不能接受的丢失）。
        /// 返回 null=成功，否则为错误描述。
        /// </summary>
        public string Save(string dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return "训练集目录为空，无法保存标注";
            try
            {
                string path = Path.Combine(dir, FileName);
                if (File.Exists(path)) File.Copy(path, path + ".bak", true);
                var j = new JObject
                {
                    ["format"] = "vision-annotations-v1",
                    ["items"] = new JArray(_items.Select(a => new JObject
                    {
                        ["image"] = a.Image,
                        ["x"] = a.X,
                        ["y"] = a.Y,
                        ["w"] = a.W,
                        ["h"] = a.H,
                        ["label"] = a.Label,
                    })),
                };
                // 原子写：失败要显式返回原因（标注写不进去必须让用户看见，不能静默）
                return SafeFile.TryWriteAllText(path, j.ToString(Formatting.Indented), out string err)
                    ? null
                    : (err ?? "写入 标注.json 失败");
            }
            catch (Exception ex)
            {
                return "保存标注失败：" + ex.Message;
            }
        }
    }
}
