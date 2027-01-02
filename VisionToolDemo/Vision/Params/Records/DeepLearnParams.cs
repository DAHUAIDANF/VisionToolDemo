namespace VisionToolDemo.Vision.Params
{
    /// <summary>
    /// 「深度学习推理」的强类型参数，字段顺序与 <c>DeepLearnTask.ParamDescriptions</c> 的 14 个槽位一一对应
    /// （其中 4~8 是 <c>RoiRegion.ParamDescs()</c> 用集合表达式 spread 进来的算子级 ROI 五项）：
    /// 0 任务类型 / 1 输入边长 / 2 窗口边长 / 3 窗口步长 /
    /// 4 启用区域（0整图 1框选） / 5 区域左 / 6 区域上 / 7 区域宽 / 8 区域高 /
    /// 9 置信度阈值 / 10 重叠抑制门限 / 11 显示类别数 / 12 人脸增强 0关1开 / 13 掩膜不透明度。
    /// 置信度/重叠门限在算子内部按 /100 换算成 0~1；ROI 框与图求交、框不在图内退回整图的规则也留在算子内。
    /// </summary>
    public sealed record DeepLearnParams(
        int TaskType,
        int InputSide,
        int WinSide,
        int WinStep,
        int RoiEnabled,
        int RoiLeft,
        int RoiTop,
        int RoiWidth,
        int RoiHeight,
        int Confidence,
        int Iou,
        int TopN,
        int FaceEnhance,
        int MaskAlpha) : ITaskParams;
}
