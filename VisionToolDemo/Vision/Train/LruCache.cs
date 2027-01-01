using System;
using System.Collections.Generic;

namespace VisionToolDemo.Vision.Train
{
    /// <summary>
    /// 定容 LRU 缓存（最近使用优先保留）。
    ///
    /// 用在标注页的图片解码结果上：翻上一张/下一张时同一张图会被反复重读+重解码，
    /// 4K 图一次解码几十毫秒，连续翻页就明显顿。缓存里只留最近几张（4 张 ≈ 几十 MB），
    /// 既够"来回翻"，又不会把内存顶爆。
    ///
    /// 线程安全：解码在后台线程写、界面线程读，内部加锁。
    /// </summary>
    public sealed class LruCache<TKey, TValue> where TValue : class
    {
        private readonly int _capacity;
        private readonly object _lock = new();
        private readonly Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>> _map;
        private readonly LinkedList<KeyValuePair<TKey, TValue>> _order = new();

        public LruCache(int capacity)
        {
            if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), "容量至少为 1");
            _capacity = capacity;
            _map = new Dictionary<TKey, LinkedListNode<KeyValuePair<TKey, TValue>>>(capacity);
        }

        public int Capacity => _capacity;

        public int Count
        {
            get { lock (_lock) return _map.Count; }
        }

        /// <summary>取值；命中会把该项提到"最近使用"。线程安全。</summary>
        public bool TryGet(TKey key, out TValue value)
        {
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var node))
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                    value = node.Value.Value;
                    return true;
                }
            }
            value = null;
            return false;
        }

        /// <summary>写入并返回被淘汰的旧值（没有淘汰则返回 null），便于调用方释放资源。</summary>
        public TValue Set(TKey key, TValue value)
        {
            if (value == null) return null;
            TValue evicted = null;
            lock (_lock)
            {
                if (_map.TryGetValue(key, out var existing))
                {
                    existing.Value = new KeyValuePair<TKey, TValue>(key, value);
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                    return null;
                }
                _map[key] = _order.AddFirst(new KeyValuePair<TKey, TValue>(key, value));
                if (_map.Count > _capacity)
                {
                    var last = _order.Last;
                    if (last != null)
                    {
                        _order.RemoveLast();
                        _map.Remove(last.Value.Key);
                        evicted = last.Value.Value;
                    }
                }
            }
            return evicted;
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
                _order.Clear();
            }
        }
    }
}
