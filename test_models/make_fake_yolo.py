"""
生成"假 YOLO"ONNX 模型（纯合成，用于验证外部模型导入链路）。

为什么要它：项目里没有真实 YOLO 权重（AGPL 也不适合随仓库分发），
但"外部导入 .onnx 能不能用"这条链必须可回归：
  · 输出布局判别（YOLOv5 [1,N,5+C] / YOLOv8 [1,4+C,N] / YOLOv8-seg 双输出）
  · 置信度口径（v5 有 objectness，v8 没有）与类别索引
  · letterbox 坐标映射回原图
  · 各类明确报错（形状不认识、输入非正方形）

做法：输入 → ReduceMean([2,3]) → MatMul(W=0) → Add(固定 bias) → Reshape，
所以输出确实是模型算出来的，但值由 bias 决定（可精确断言），且图里 input 真被用到。

用法：python make_fake_yolo.py [输出目录]
"""
import sys
import os
import numpy as np
import onnx
from onnx import helper, TensorProto


def _build(out_shape, values, input_shape, out_name="output0"):
    """构造一个输出恒为 values（按 out_shape 的 C 主序展开）的单输出模型"""
    c_dim = out_shape[1]
    n_dim = out_shape[2]
    flat = np.asarray(values, dtype=np.float32).reshape(1, c_dim * n_dim)

    inp = helper.make_tensor_value_info("images", TensorProto.FLOAT, list(input_shape))
    out = helper.make_tensor_value_info(out_name, TensorProto.FLOAT, list(out_shape))

    w = helper.make_tensor("w", TensorProto.FLOAT, [3, c_dim * n_dim], np.zeros((3, c_dim * n_dim), np.float32))
    b = helper.make_tensor("b", TensorProto.FLOAT, [1, c_dim * n_dim], flat)
    shp3 = helper.make_tensor("shp3", TensorProto.INT64, [2], np.array([1, 3], np.int64))
    shpo = helper.make_tensor("shpo", TensorProto.INT64, [3], np.array(list(out_shape), np.int64))

    nodes = [
        # opset 13 的 ReduceMean 用属性写 axes（opset 18 才改成输入）
        helper.make_node("ReduceMean", ["images"], ["mean"], axes=[2, 3], keepdims=1),
        helper.make_node("Reshape", ["mean", "shp3"], ["m3"]),
        helper.make_node("MatMul", ["m3", "w"], ["mm"]),
        helper.make_node("Add", ["mm", "b"], ["sum"]),
        helper.make_node("Reshape", ["sum", "shpo"], [out_name]),
    ]
    graph = helper.make_graph(nodes, "fake_yolo", [inp], [out], [w, b, shp3, shpo])
    model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 13)])
    model.ir_version = 8
    onnx.checker.check_model(model)
    return model


def _v5_rows(rows, n=12):
    """rows: [(cx,cy,w,h,obj,[cls...])] → [1,N,5+C] 数组（补零到 n 个锚框，与真实导出的 N>>列数 一致）"""
    arr = np.zeros((1, n, 5 + len(rows[0][5])), dtype=np.float32)
    for i, r in enumerate(rows):
        arr[0, i] = list(r[0:4]) + [r[4]] + list(r[5])
    return arr


def _v8_cols(rows, nc, n=12):
    """rows: [(cx,cy,w,h,[cls...])] → [1,4+C,N]（列主序，补零到 n 个锚框）"""
    arr = np.zeros((1, 4 + nc, n), dtype=np.float32)
    for i, r in enumerate(rows):
        arr[0, 0:4, i] = r[0:4]
        arr[0, 4:4 + nc, i] = r[4]
    return arr


def main(out_dir):
    os.makedirs(out_dir, exist_ok=True)
    side = (1, 3, 320, 320)

    # ① YOLOv5 两分类：4 个锚框
    #   b0 有效（obj .9 × c1 .85 = .765 → class 1）
    #   b1 与 b0 同类重叠 → NMS 抑制
    #   b2 与 b0 同位置但另一类（obj .7 × c0 .9 = .63 → class 0）→ 跨类不抑制，保留
    #   b3 obj .05 → 低于阈值丢弃
    v5 = _v5_rows([
        (100, 100, 40, 40, 0.90, [0.10, 0.85]),
        (104, 104, 40, 40, 0.85, [0.10, 0.80]),
        (104, 104, 40, 40, 0.70, [0.90, 0.10]),
        (250, 200, 20, 20, 0.05, [0.50, 0.50]),
    ])
    onnx.save(_build([1, 12, 7], v5, side), os.path.join(out_dir, "yolo_v5_2cls.onnx"))

    # ② YOLOv8 三分类：4 个锚框（无 objectness，得分就是类别概率）
    v8 = _v8_cols([
        (160, 120, 64, 48, [0.02, 0.05, 0.93]),   # class 2，得分 .93
        (300, 300, 8, 8, [0.40, 0.10, 0.10]),     # 低于阈值丢弃
        (162, 122, 64, 48, [0.01, 0.04, 0.90]),   # 与 b0 同类重叠 → NMS 抑制
        (50, 50, 10, 10, [0.00, 0.00, 0.00]),     # 丢弃
    ], 3)
    onnx.save(_build([1, 7, 12], v8, side), os.path.join(out_dir, "yolo_v8_3cls.onnx"))

    # ③ YOLOv8 单分类：[1,5,N] —— 旧实现把它当 v5 解析，一个框都出不来
    v8s = _v8_cols([
        (160, 120, 64, 48, [0.90]),   # 有效
        (10, 10, 4, 4, [0.10]),
        (20, 20, 4, 4, [0.05]),
        (30, 30, 4, 4, [0.00]),
    ], 1)
    onnx.save(_build([1, 5, 12], v8s, side), os.path.join(out_dir, "yolo_v8_1cls.onnx"))

    # ④ YOLOv8-seg 两分类：检测头 [1,4+2+32,N] + 原型 [1,32,64,64]
    nc, n = 2, 64
    det = np.zeros((1, 4 + nc + 32, 64), np.float32)
    det[0, 0:4, 0] = [160, 120, 64, 48]
    det[0, 4:6, 0] = [0.05, 0.90]          # class 1，得分 .90
    det[0, 6:, 0] = 1.0                    # 原型系数：与全 1 原型相乘 → sigmoid(32?) 很大 → 掩膜全亮
    det[0, 0:4, 1] = [60, 60, 20, 20]
    det[0, 4:6, 1] = [0.02, 0.03]          # 低于阈值
    det[0, 6:, 1] = 0.0
    m = _build([1, 38, 64], det, side)
    proto = helper.make_tensor("proto_val", TensorProto.FLOAT, [1, 32, 64, 64],
                               np.ones((1, 32, 64, 64), np.float32))
    m.graph.node.append(helper.make_node("Constant", [], ["output1"], value=proto))
    m.graph.output.append(helper.make_tensor_value_info("output1", TensorProto.FLOAT, [1, 32, 64, 64]))
    onnx.checker.check_model(m)
    onnx.save(m, os.path.join(out_dir, "yolo_v8_seg_2cls.onnx"))

    # ⑤ 非正方形输入：应提示"请手动设置输入边长"而不是硬跑
    onnx.save(_build([1, 7, 12], v8, (1, 3, 320, 480)), os.path.join(out_dir, "yolo_v8_nonsquare.onnx"))

    # ⑥ 形状不认识：分类 logits [1,3]
    onnx.save(_build([1, 3, 1], np.array([[0.1], [0.6], [0.3]], np.float32), side), os.path.join(out_dir, "not_a_yolo.onnx"))

    for f in sorted(os.listdir(out_dir)):
        if f.endswith(".onnx"):
            print("%-26s %6.1f KB" % (f, os.path.getsize(os.path.join(out_dir, f)) / 1024))


if __name__ == "__main__":
    main(sys.argv[1] if len(sys.argv) > 1 else os.path.dirname(os.path.abspath(__file__)))



