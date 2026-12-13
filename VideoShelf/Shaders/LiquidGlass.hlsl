// ガラス（屈折あり）の板を描くピクセルシェーダー。
// 入力は「板の後ろにある画面」（少しぼかしたもの）。板より Inset だけ大きい範囲を受け取り、
// 内側の角丸の四角をガラスの板とする。
// 飾りは控えめに：縁から細い帯（Lens.y）の中だけ、外側の景色をレンズのように引き込んで曲げる。
// 色のにじみは付けない。光は縁の髪の毛ほどの線だけ、影はごく淡く。
// ソフトウェア描画でも動くよう ps_2_0 で書く。
//
// コンパイル: d3dcompiler_47 で ps_2_0、出力は LiquidGlass.ps（Resource として埋め込む）。

sampler2D Input : register(s0);
float4 SizeRadius : register(c0); // x,y: 入力の大きさ（DIP）、z: 角丸の半径、w: 板の外側の余白（Inset）
float4 Lens : register(c1);       // x: 曲げる量（DIP）、y: 曲げる帯の幅（DIP）、z: 縁の光の強さ、w: 影の濃さ
float4 Tint : register(c2);       // rgb: 板の色、a: 混ぜる量

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 size = SizeRadius.xy;
    float2 p = uv * size - size * 0.5;              // 中心が原点
    float2 hs = size * 0.5 - SizeRadius.w;          // 板の半分の大きさ
    float r = SizeRadius.z;

    // 角丸の四角までの距離（内側が負）
    float2 q = abs(p) - hs + r;
    float2 qp = max(q, 0);
    float lq = length(qp);
    float d = lq + min(max(q.x, q.y), 0) - r;

    // 縁の向き（外向き）
    float2 nSide = (q.x > q.y) ? float2(1, 0) : float2(0, 1);
    float2 n = (lq > 0.001 ? qp / lq : nSide) * sign(p);

    // 縁の細い帯の中だけ、縁に近いほど強く曲げる
    float t = saturate(1 + d / Lens.y);
    float t2 = t * t;
    float4 c = tex2D(Input, uv + n * (Lens.x * t2) / size);

    // 写すものが無い所（窓の外側など）は板の色で埋める（黒くならないように）
    float3 col = c.rgb + Tint.rgb * (1 - c.a);
    // 板の色を混ぜる（曲がる帯では少し薄くして、曲がる景色を見せる）
    col = lerp(col, Tint.rgb, Tint.a * (1 - 0.5 * t2));
    // 縁の細い光（上側だけ少し強く）
    float edgeLine = saturate(1 + d / 1.5);
    col += edgeLine * (0.5 + 0.5 * saturate(-n.y)) * Lens.z;

    // 板の形（縁はなめらかに）と、ごく淡い影
    float a = saturate(0.5 - d);
    float sh = saturate(1 - d / 10);
    float shadow = Lens.w * sh * sh * (1 - a);
    return float4(col * a, a + shadow);
}
