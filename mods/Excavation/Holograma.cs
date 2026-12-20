using System.Numerics;
using Meitou.Modding;

namespace Excavation;

/// O volume que vai sair, como um holograma: o contorno exato do buraco na rocha que se vê, o lado de dentro em grade por ele, e o resto
/// do volume através da montanha. Onde duas figuras se encontram não há parede: a planta inteira aparece como um vão só. Calculado por pixel, sobre a profundidade da cena, então nunca some dentro da pedra.
public static class Holograma
{
    public enum Jeito { Tunel = 1, Buraco = 2, Rampa = 3 }

    /// X é para a frente a partir da origem. De e Ate recortam o trecho que falta; o perfil vai do Inicio ao Fim inteiros.
    public sealed record Figura(Jeito Jeito, Vector3 Origem, Vector2 Frente, float De, float Ate, Vector4 Planta, float Topo, Vector3 Cor, float Forca, float RaioX)
    {
        public float Inicio { get; init; }
        public float Fim { get; init; }
        /// Meia largura e meia altura do túnel em Colunas pontos, do Inicio ao Fim.
        public (float Largura, float Altura)[]? Perfil { get; init; }
        /// 1 quando a luz corre por ela: na mira e onde se cava.
        public float Onda { get; init; }
        /// Já está cavada: só se vê através da montanha, e nunca por cima da rocha de verdade.
        public bool Aberta { get; init; }
    }

    public const int Vagas = 12;
    const int Colunas = 64;
    const float LarguraMaxima = 256, AlturaMaxima = 64;

    /// O que desenhar; trocado inteiro a cada quadro.
    public static volatile Figura[] Figuras = [];

    static readonly PostTexture Perfis = new(Colunas, Vagas, PostTextureFormat.Rgba8, PostTextureFilter.Linear);
    static readonly byte[] Pontos = new byte[Colunas * Vagas * 4];

    public static void Instalar(ModContext c) => c.AddPostPass(new PostPass("excavation preview", Shader) { Prepare = Preparar });

    public static readonly Vector3 Azul = new(0.16f, 0.52f, 1f), Vermelho = new(1f, 0.22f, 0.12f);

    public static Figura De(Tunel tunel, float de, Vector3 cor, float forca, float raioX)
    {
        var inteiro = tunel with { Fim = tunel.Planta.Forma.Fim + 4 };
        var perfil = new (float, float)[Colunas];
        for (int i = 0; i < Colunas; i++) perfil[i] = inteiro.Secao(inteiro.Inicio + (inteiro.Fim - inteiro.Inicio) * i / (Colunas - 1));
        return new(Jeito.Tunel, tunel.Origem, tunel.Planta.Frente, MathF.Max(de, inteiro.Inicio), inteiro.Fim, default, 90, cor, forca, raioX)
        {
            Inicio = inteiro.Inicio, Fim = inteiro.Fim, Perfil = perfil,
        };
    }

    public static Figura De(Planta planta, float piso, float topo, Vector3 cor, float forca, float raioX)
    {
        var f = planta.Forma;
        // Até duas caixas, uma atrás da outra: largura da primeira, onde ela acaba, largura da segunda. Ou um raio.
        var p = f.RaioCirculo > 0 ? new Vector4(0, 0, 0, f.RaioCirculo) : new Vector4(f.Caixas[0].MeiaLargura, f.Caixas[0].X1, f.Caixas[^1].MeiaLargura, 0);
        return new(Jeito.Buraco, new(planta.Origem.X, piso, planta.Origem.Y), planta.Frente, f.Inicio, f.Fim, p, topo - piso, cor, forca, raioX);
    }

    public static Figura Rampa(Planta planta, float piso, float sobe, float de, Vector3 cor, float forca) =>
        new(Jeito.Rampa, new(planta.Origem.X, piso, planta.Origem.Y), planta.Frente, de, planta.Forma.Fim,
            new(planta.Forma.Caixas[0].MeiaLargura, sobe * planta.Forma.Fim, 0, 0), 0, cor, forca, 1);

    static void Preparar(PostPassFrame q)
    {
        var figuras = Figuras;
        if (figuras.Length == 0 || !q.HasScene)
        {
            q.Skip = true;
            return;
        }
        float alto = MathF.Tan(q.FieldOfView / 2);
        var v = q.View;
        q.Set("uDireita", new Vector3(v.M11, v.M21, v.M31) * alto * q.Aspect);
        q.Set("uCima", new Vector3(v.M12, v.M22, v.M32) * (q.TopDown ? -alto : alto));
        q.Set("uFundo", new Vector3(v.M13, v.M23, v.M33));
        q.Set("uPixel", 2 * alto / q.Height);
        for (int i = 0; i < Vagas; i++)
        {
            if (i >= figuras.Length)
            {
                q.Set($"uA[{i}]", Vector4.Zero);
                continue;
            }
            var f = figuras[i];
            q.Set($"uA[{i}]", new Vector4(f.Origem - q.Eye, (float)f.Jeito));
            q.Set($"uB[{i}]", new Vector4(f.Frente, f.De, f.Ate));
            q.Set($"uC[{i}]", f.Jeito == Jeito.Tunel ? new(f.Inicio, f.Fim, 0, 0) : f.Planta);
            q.Set($"uD[{i}]", new Vector4(f.Cor, f.Forca));
            q.Set($"uE[{i}]", new Vector4(f.Topo, f.RaioX, f.Onda, f.Aberta ? 1 : 0));
            if (f.Perfil is not { } perfil) continue;
            for (int x = 0; x < Colunas; x++)
            {
                int n = (i * Colunas + x) * 4;
                Pontos[n] = Byte(perfil[x].Largura / LarguraMaxima);
                Pontos[n + 1] = Byte(perfil[x].Altura / AlturaMaxima);
            }
        }
        Perfis.SetPixels(Pontos);
        q.Bind("uPerfis", Perfis);

        static byte Byte(float f) => (byte)MathF.Round(Math.Clamp(f, 0, 1) * 255);
    }

    const string Shader = """
        #version 330 core
        in vec2 vUv;
        out vec4 oCor;
        uniform sampler2D uImage;
        uniform sampler2D uDepth;
        uniform sampler2D uPerfis;
        uniform vec2 uPlanes;
        uniform float uTime;
        uniform vec3 uDireita, uCima, uFundo;
        uniform float uPixel;
        const int VAGAS = 12;
        uniform vec4 uA[VAGAS], uB[VAGAS], uC[VAGAS], uD[VAGAS], uE[VAGAS];
        """ + PostPass.DepthGlsl + """

        // A figura da vez: origem (relativa ao olho) e jeito, frente e trecho, medidas, cor e força; topo, raio-x, onda e se já está aberta.
        vec4 A, B, C, D, E;
        int vaga;

        void carrega(int i) { vaga = i; A = uA[i]; B = uB[i]; C = uC[i]; D = uD[i]; E = uE[i]; }

        // Para o espaço da figura: x para a frente, y altura, z para o lado.
        vec3 gira(vec3 p) { return vec3(dot(p.xz, B.xy), p.y, dot(p.xz, vec2(-B.y, B.x))); }

        vec2 secao(float x)
        {
            float u = (0.5 + 63.0 * clamp((x - C.x) / max(C.y - C.x, 1.0), 0.0, 1.0)) / 64.0;
            return max(textureLod(uPerfis, vec2(u, (float(vaga) + 0.5) / float(VAGAS)), 0.0).rg * vec2(256.0, 64.0), vec2(0.5));
        }

        // Distância aproximada, positiva dentro, sem contar o piso.
        float lados(vec3 p)
        {
            float f = min(p.x - B.z, B.w - p.x);
            if (A.w < 1.5)
            {
                vec2 s = secao(p.x);
                vec2 q = vec2(p.z / s.x, (p.y - 0.55 * s.y) / s.y);
                return min(f, (1.0 - length(q)) * min(s.x, s.y));
            }
            if (C.w > 0.0) return C.w - length(p.xz);
            float primeira = min(C.x - abs(p.z), C.y - p.x), segunda = min(C.z - abs(p.z), p.x - C.y + 0.01);
            return min(f, max(primeira, C.y >= B.w ? -1e5 : segunda));
        }

        float dentro(vec3 p) { return min(lados(p), p.y); }

        float linha(float onde, float passo, float px)
        {
            float d = abs(fract(onde / passo - 0.5) - 0.5) * passo, meia = max(0.28, px * 0.55);
            return (1.0 - smoothstep(meia, meia + px, d)) * clamp(passo / (px * 5.0), 0.0, 1.0);
        }

        vec3 normal(vec3 p)
        {
            const float e = 0.6;
            float f = dentro(p);
            return normalize(vec3(dentro(p + vec3(e, 0, 0)) - f, dentro(p + vec3(0, e, 0)) - f, dentro(p + vec3(0, 0, e)) - f) + 1e-5);
        }

        // Grade de 2 m na superfície do volume.
        float grade(vec3 p, vec3 n, float px)
        {
            if (p.y < 0.8) return max(linha(p.x, 20.0, px), linha(p.z, 20.0, px));
            if (A.w < 1.5 && abs(n.x) > 0.8) return max(linha(p.z, 20.0, px), linha(p.y, 20.0, px)); // a parede do fundo
            float aneis = linha(p.x, 20.0, px);
            if (A.w < 1.5)
            {
                vec2 s = secao(p.x);
                float volta = atan((p.y - 0.55 * s.y) / s.y, p.z / s.x) * 8.0 / 3.14159;
                return max(aneis, linha(volta * 18.0, 18.0, px));
            }
            float ao = abs(n.x) > abs(n.z) ? p.z : p.x;
            if (C.w > 0.0) ao = atan(p.z, p.x) * C.w;
            return max(linha(ao, 20.0, px), linha(p.y, 10.0, px));
        }

        void pinta(inout vec3 cor, vec3 nova, float quanto) { cor = mix(cor, nova, clamp(quanto, 0.0, 1.0)); }

        // O ponto (a partir do olho) cai dentro de outra figura? Qual; -1 se de nenhuma.
        int outra(vec3 ponto)
        {
            int eu = vaga, achada = -1;
            for (int i = 0; i < VAGAS && achada < 0; i++)
            {
                if (i == eu || uA[i].w < 0.5 || uA[i].w > 2.5) continue;
                carrega(i);
                vec3 p = gira(ponto - A.xyz);
                if (p.y > -0.5 && p.y < E.x && p.x > B.z && p.x < B.w && lados(p) > 0.4) achada = i;
            }
            carrega(eu);
            return achada;
        }

        // Onde o raio entra e sai da caixa da figura.
        vec2 caixa(vec3 o, vec3 d)
        {
            float meia = C.w > 0.0 ? C.w : A.w < 1.5 ? 256.0 : max(C.x, C.z);
            vec3 mn = vec3(B.z, 0.0, -meia) - 8.0, mx = vec3(B.w, E.x, meia) + 8.0, inv = 1.0 / (d + vec3(equal(d, vec3(0.0))) * 1e-6);
            vec3 ta = (mn - o) * inv, tb = (mx - o) * inv, lo = min(ta, tb), hi = max(ta, tb);
            return vec2(max(max(lo.x, lo.y), max(lo.z, 0.0)), min(hi.x, min(hi.y, hi.z)));
        }

        // Anda pelo volume até trocar de lado; -1 se não troca.
        float cruza(vec3 o, vec3 d, float de, float ate, bool aberto)
        {
            float passo = (ate - de) / 56.0, antes = de, achou = -1.0;
            for (int i = 1; i <= 56; i++)
            {
                float t = de + passo * float(i);
                if (dentro(o + d * t) > 0.0 != aberto) { achou = t; break; }
                antes = t;
            }
            if (achou < 0.0) return achou;
            for (int i = 0; i < 7; i++)
            {
                float m = (antes + achou) * 0.5;
                if (dentro(o + d * m) > 0.0 != aberto) achou = m; else antes = m;
            }
            return achou;
        }

        void volume(inout vec3 cor, vec3 dir, float cena, bool ceu)
        {
            vec3 o = gira(-A.xyz), d = gira(dir);
            vec2 vao = caixa(o, d);
            if (vao.x >= vao.y || cena > vao.y) return;

            vec4 tinta = D;
            vec3 claro = mix(tinta.rgb, vec3(1.0), 0.6), chao = o + d * cena;
            float px = cena * uPixel, f = lados(chao), onda = 0.0;
            bool aberto = cena >= vao.x && !ceu && f > 0.0 && chao.y > 1.5;
            if (E.w > 0.5 && (aberto || dentro(o) > 0.0)) return;
            bool contorno = !ceu && cena >= vao.x && E.w < 0.5 && abs(f) < 40.0 && outra(dir * cena) < 0;
            float raioX = E.y, sobe = smoothstep(0.5, 4.0, chao.y);

            float achou = cruza(o, d, max(vao.x, cena), vao.y, aberto);
            if (aberto)
            {
                // Pela passagem, o olhar segue na peça vizinha.
                for (int n = 0; n < 4 && achou > 0.0; n++)
                {
                    int i = outra(dir * achou);
                    if (i < 0) break;
                    if (uE[i].w > 0.5) { achou = -1.0; break; }
                    carrega(i);
                    o = gira(-A.xyz); d = gira(dir);
                    achou = cruza(o, d, achou, caixa(o, d).y, true);
                }
            }
            else if (achou > 0.0 && (raioX <= 0.0 || outra(dir * achou) >= 0)) achou = -1.0;

            if (achou > 0.0)
            {
                vec3 p = o + d * achou, n = normal(p), vista = normalize(d);
                float fundo = (achou - cena) * length(d), de_lado = abs(dot(n, vista));
                float g = grade(p, n, achou * uPixel / max(de_lado, 0.2));
                onda = E.z * exp(-abs(p.x - fract(uTime * 0.28) * (B.w - B.z + 60.0) - B.z + 30.0) / 9.0);
                if (aberto)
                {
                    // Pelo buraco: escuro no fundo, com as paredes em grade.
                    float perto = exp(-fundo / 260.0);
                    pinta(cor, tinta.rgb * (0.05 + 0.20 * perto + 0.16 * onda + 0.10 * (1.0 - de_lado)), 0.80 * tinta.a);
                    pinta(cor, mix(tinta.rgb, claro, perto), g * (0.25 + 0.65 * perto) * tinta.a);
                }
                else
                {
                    float some = mix(0.65, 1.0, exp(-fundo / 900.0)) * raioX * tinta.a, borda = pow(1.0 - de_lado, 2.5);
                    pinta(cor, tinta.rgb, (0.15 + 0.40 * borda + 0.16 * onda) * some);
                    pinta(cor, claro, (g * 0.38 + borda * 0.18) * some);
                }
            }

            // A planta baixa: o traço do piso através da montanha, só por fora do vão inteiro.
            if (!aberto && raioX > 0.0 && d.y < 0.0)
            {
                float t = (0.6 - o.y) / d.y;
                vec3 p = o + d * t;
                if (t > cena && t < vao.y * 1.02)
                {
                    float q = t * uPixel / max(abs(normalize(d).y), 0.3), l = lados(p), grosso = max(1.0, q);
                    if (l > -grosso * 3.0 && outra(dir * t) < 0)
                    {
                        if (l > 0.0) pinta(cor, tinta.rgb, 0.16 * raioX * tinta.a);
                        pinta(cor, claro, (1.0 - smoothstep(grosso, grosso + q * 1.3, abs(l))) * 1.1 * raioX * tinta.a);
                    }
                }
            }

            // O contorno do buraco na superfície, com um brilho para fora.
            if (contorno)
            {
                float grosso = max(0.8, px);
                pinta(cor, tinta.rgb, exp(-max(-f, 0.0) / 5.0) * (f > 0.0 ? 0.0 : 0.45) * sobe * tinta.a);
                pinta(cor, claro, (1.0 - smoothstep(grosso, grosso + px * 1.3, abs(f))) * sobe * tinta.a);
            }
        }

        void rampa(inout vec3 cor, vec3 dir, float cena)
        {
            vec3 o = gira(-A.xyz), d = gira(dir);
            float sobe = C.y / max(B.w, 1.0), t = (o.x * sobe - o.y + 1.5) / (d.y - d.x * sobe);
            vec3 p = o + d * t;
            float f = min(min(p.x - B.z, B.w - p.x), C.x - abs(p.z));
            if (t <= 0.0 || f < -8.0) return;
            float px = t * uPixel, por = (t < cena ? 1.0 : 0.6) * D.a;
            float g = max(linha(p.x, 20.0, px / max(abs(normalize(d).y), 0.25)), linha(p.z, 20.0, px));
            vec3 claro = mix(D.rgb, vec3(1.0), 0.6);
            if (f > 0.0)
            {
                pinta(cor, D.rgb, (0.30 + 0.2 * exp(-abs(p.x - fract(uTime * 0.28) * B.w) / 9.0)) * por);
                pinta(cor, claro, g * 0.5 * por);
            }
            pinta(cor, claro, (1.0 - smoothstep(1.1, 1.1 + px * 1.5, abs(f))) * por);
        }

        // A profundidade entre os pixels, quando são da mesma superfície: o contorno não serrilha.
        float profundidade(out bool ceu)
        {
            ivec2 tam = textureSize(uDepth, 0);
            vec2 p = vUv * vec2(tam) - 0.5, q = fract(p);
            ivec2 i = ivec2(floor(p)), m = tam - 1;
            float a = texelFetch(uDepth, clamp(i, ivec2(0), m), 0).r, b = texelFetch(uDepth, clamp(i + ivec2(1, 0), ivec2(0), m), 0).r,
                c = texelFetch(uDepth, clamp(i + ivec2(0, 1), ivec2(0), m), 0).r, e = texelFetch(uDepth, clamp(i + 1, ivec2(0), m), 0).r;
            float perto = q.y < 0.5 ? (q.x < 0.5 ? a : b) : (q.x < 0.5 ? c : e);
            ceu = depthIsSky(perto);
            if (ceu) return 1e7;
            float z = depthViewZ(perto, uPlanes);
            vec4 zs = vec4(depthViewZ(a, uPlanes), depthViewZ(b, uPlanes), depthViewZ(c, uPlanes), depthViewZ(e, uPlanes));
            if (any(greaterThan(abs(zs - z), vec4(z * 0.03)))) return z;
            return mix(mix(zs.x, zs.y, q.x), mix(zs.z, zs.w, q.x), q.y);
        }

        void figura(inout vec3 cor, vec3 dir, float cena, bool ceu)
        {
            if (A.w < 0.5) return;
            if (A.w > 2.5) rampa(cor, dir, cena);
            else volume(cor, dir, cena, ceu);
        }

        void main()
        {
            vec4 imagem = texture(uImage, vUv);
            vec3 cor = imagem.rgb, dir = uDireita * (vUv.x * 2.0 - 1.0) + uCima * (vUv.y * 2.0 - 1.0) - uFundo;
            bool ceu;
            float cena = profundidade(ceu);
            for (int i = VAGAS - 1; i >= 0; i--)
            {
                carrega(i);
                figura(cor, dir, cena, ceu);
            }
            oCor = vec4(cor, imagem.a);
        }
        """;
}
