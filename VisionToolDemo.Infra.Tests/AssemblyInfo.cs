using Xunit;

// 被测对象（AppLog）是进程级单例静态状态：日志目录、去重窗口、失败熔断标记都在静态字段里。
// 并行跑测试会让"A 测试刚初始化目录，B 测试就把它删了"这类互相污染随机出现，
// 这类失败查起来极费时间，所以这里直接关掉并行（整个程序集只有几十个快速用例，串行开销可忽略）。
[assembly: CollectionBehavior(DisableTestParallelization = true)]
