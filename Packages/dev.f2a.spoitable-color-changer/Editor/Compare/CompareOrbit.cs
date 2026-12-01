using System;
using UnityEngine;

namespace faketuna.spoitable_color_changer.editor
{
    /// <summary>
    /// 色の比較のカメラ(すべてのサムネイルで共有する)。注視点のまわりを回る、シーンビューと同じ操作。
    /// 座標はアバターのルートから見た位置(ルートの回転を除いた空間。アバターは +Z を向く)。
    /// </summary>
    [Serializable]
    internal struct CompareOrbit
    {
        public const float FieldOfView = 30f;
        private const float MinDistance = 0.01f;
        private const float MaxDistance = 100f;

        public Vector3 pivot;
        public float yaw;
        public float pitch;
        public float distance;

        /// <summary>正面から見る初期の向き。</summary>
        public static CompareOrbit Front => new CompareOrbit { yaw = 180f, pitch = 5f, distance = 2f, pivot = new Vector3(0f, 1f, 0f) };

        public Quaternion Rotation => Quaternion.Euler(pitch, yaw, 0f);

        public Vector3 Position => pivot - Rotation * Vector3.forward * distance;

        /// <summary>球(中心と半径)が画面にちょうど収まる距離に置く(向きは変えない)。</summary>
        public void Frame(Vector3 center, float radius)
        {
            pivot = center;
            var half = FieldOfView * 0.5f * Mathf.Deg2Rad;
            distance = Mathf.Clamp(Mathf.Max(radius, 0.005f) / Mathf.Sin(half) * 1.02f, MinDistance, MaxDistance);
        }

        /// <summary>左ドラッグ: 注視点を中心に回す。delta は画面上の移動量(ポイント)。</summary>
        public void Rotate(Vector2 delta)
        {
            yaw = Mathf.Repeat(yaw + delta.x * 0.4f, 360f);
            pitch = Mathf.Clamp(pitch + delta.y * 0.4f, -89f, 89f);
        }

        /// <summary>中ボタンドラッグ: 平行移動。viewHeight はサムネイルの高さ(ポイント)。</summary>
        public void Pan(Vector2 delta, float viewHeight)
        {
            var perPoint = 2f * distance * Mathf.Tan(FieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Max(viewHeight, 1f);
            var rot = Rotation;
            pivot += (rot * Vector3.left * delta.x + rot * Vector3.up * delta.y) * perPoint;
        }

        /// <summary>ホイール: 注視点に向かって近づく・離れる。</summary>
        public void Zoom(float wheel)
        {
            distance = Mathf.Clamp(distance * Mathf.Pow(1.08f, wheel), MinDistance, MaxDistance);
        }

        /// <summary>サムネイルの中の位置(0〜1、左上が 0)を通る視線。</summary>
        public Ray RayAt(Vector2 normalized)
        {
            var tan = Mathf.Tan(FieldOfView * 0.5f * Mathf.Deg2Rad);
            var local = new Vector3((normalized.x * 2f - 1f) * tan, (1f - normalized.y * 2f) * tan, 1f);
            return new Ray(Position, (Rotation * local).normalized);
        }

        /// <summary>
        /// 注視点を point に移す。向きは変えず、カメラを画面と平行に動かして point を真ん中に持ってくる
        /// (見ている大きさが変わらないよう、奥行きは変えない)。
        /// </summary>
        public void PivotTo(Vector3 point)
        {
            var position = Position;
            var forward = Rotation * Vector3.forward;
            var depth = Vector3.Dot(point - position, forward);
            if (depth < MinDistance) return; // カメラの後ろ(ありえないが念のため)
            pivot = point;
            distance = Mathf.Min(depth, MaxDistance);
        }
    }
}
