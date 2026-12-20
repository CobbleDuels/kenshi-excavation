using System.Numerics;

namespace Excavation;

/// Sorteia a planta de uma caverna conforme o tipo: uma entrada, salas em ramos e um beco, descendo por corredores em curva.
/// Numa parede de montanha a boca sai na parede; em chão aberto uma rampa desce até ter rocha por cima.
/// Só aceita o que tem rocha suficiente por cima e não encosta num ramo já posto.
public sealed class Gerador(int semente, Tipo tipo, Func<float, float, float> altura)
{
    const float PassoDoCorredor = 30, Cobertura = 22, Parede = 44, PisoMinimo = 110, Rampa = 0.5f;

    readonly record struct Ponta(Vector2 P, float Piso, float Largura, float Altura, float Rumo);

    readonly Random _r = new(semente);
    readonly List<Trecho> _trechos = [];
    Vector2 _face, _frente;

    /// "parede" é o ponto apontado, "fora" de onde se olha. null quando a montanha não comporta a caverna ali.
    public Caverna? Gerar(string id, Vector3 fora, Vector3 parede)
    {
        Vector2 alvo = new(parede.X, parede.Z), frente = Vector2.Normalize(alvo - new Vector2(fora.X, fora.Z));
        float H(float ao) => altura(alvo.X + frente.X * ao, alvo.Y + frente.Y * ao);

        // A face da montanha, e para trás dela o ponto em que o chão já está no nível de quem olha.
        float piso = altura(fora.X, fora.Z), face = -90, recuo = 18, desce = 0;
        while (face < 150 && H(face) < piso + 30) face += 3;
        if (face < 150)
        {
            for (float r = 18; r <= 108; r += 6)
            {
                if (H(face - r) < H(face - recuo)) recuo = r;
                if (H(face - r) <= piso + 0.5f) break;
            }
            piso = MathF.Max(piso, H(face - recuo));
        }
        else
        {
            (face, recuo, desce) = (0, 60, Rampa);
            piso = H(0);
            while (recuo < 300 && H(recuo - 18) < piso - Rampa * (recuo - 18) + 1.55f * 48 + 8) recuo += 6;
            if (recuo >= 300) return null;
            face = recuo; // daqui em diante é embaixo da terra
        }
        var boca = alvo + frente * (face - recuo);
        (_face, _frente) = (alvo + frente * face, frente);

        for (int tentativa = 0; tentativa < 400; tentativa++)
        {
            _trechos.Clear();
            float rumo = MathF.Atan2(frente.Y, frente.X);
            float largura = Entre(40, 48);
            // O começo é reto, para a boca sair inteira na parede.
            var dentro = boca + frente * (recuo + 60);
            float fundo = piso - desce * (recuo + 60);
            _trechos.Add(new(boca, dentro, piso, fundo, largura, largura, largura, largura));
            var ponta = new Ponta(dentro, fundo, largura, largura, rumo);
            if (!Coberto(dentro, fundo, largura, largura)) return null;

            if (!Planta(ponta)) continue;
            return new(id, semente, [.. _trechos], boca, frente, recuo) { Tipo = tipo };
        }
        return null;
    }

    /// As salas e os corredores de cada tipo. O beco é sempre o último trecho.
    bool Planta(Ponta entrada)
    {
        switch (tipo)
        {
            case Tipo.Vazia:
                if (Corredor(entrada, _r.Next(3, 8), 0.6f) is not { } v1 || Sala(v1) is not { } v2) return false;
                if (_r.Next(2) == 0) return Beco(Sair(v2, null));
                return Corredor(Sair(v2, null), _r.Next(4, 10), 0.7f) is { } v3 && Sala(v3) is { } v4 && Beco(Sair(v4, null));

            case Tipo.Esconderijo:
                return Corredor(entrada, _r.Next(3, 7), 0.5f) is { } e1 && Sala(e1, Entre(88, 104), Entre(54, 64)) is { } e2 && Beco(Sair(e2, null));

            case Tipo.Base:
                // Guarita, o salão, e os alojamentos que saem dele.
                return Corredor(entrada, _r.Next(3, 6), 0.4f) is { } b1 && Sala(b1) is { } guarita
                    && Corredor(Sair(guarita, Entre(-0.8f, 0.8f)), _r.Next(5, 10), 0.5f) is { } b2 && Sala(b2, Entre(145, 165), Entre(78, 88)) is { } salao
                    && Corredor(Sair(salao, Entre(0.7f, 1.6f)), _r.Next(3, 6), 0.5f) is { } b3 && Sala(b3) is not null
                    && Corredor(Sair(salao, -Entre(0.7f, 1.6f)), _r.Next(3, 6), 0.5f) is { } b4 && Sala(b4) is not null
                    && Beco(Sair(salao, Entre(-0.3f, 0.3f)));

            case Tipo.Ruina:
                return Corredor(entrada, _r.Next(6, 12), 0.5f) is { } r1 && Sala(r1, Entre(185, 205), Entre(92, 100)) is { } galeria
                    && Corredor(Sair(galeria, Lado()), _r.Next(3, 7), 0.6f) is { } r2 && Sala(r2) is not null && Beco(Sair(galeria, null));

            default:
                return Corredor(entrada, _r.Next(3, 7), 0.5f) is { } c1 && Sala(c1) is { } s1
                    && Corredor(Sair(s1, Lado()), _r.Next(5, 11), 0.6f) is { } c2 && Sala(c2) is { } s2
                    && Corredor(Sair(s1, null), _r.Next(5, 11), 0.6f) is { } c3 && Sala(c3) is { } s3
                    && Beco(Sair(_r.Next(2) == 0 ? s2 : s3, null));
        }
    }

    bool Beco(Ponta de) => Corredor(de, _r.Next(2, 4), 0.7f, fecha: true) is not null;

    float Entre(float a, float b) => a + (b - a) * _r.NextSingle();
    float Lado() => (_r.Next(2) == 0 ? -1 : 1) * Entre(0.5f, 1.5f);

    /// Sai da sala para qualquer lado menos por onde entrou; o corredor começa na parede da sala.
    Ponta Sair(Ponta sala, float? virada)
    {
        float rumo = sala.Rumo + (virada ?? Entre(-2.2f, 2.2f));
        return sala with { Rumo = rumo, P = sala.P + Para(rumo) * (sala.Largura - 10), Largura = Entre(36, 46), Altura = Entre(34, 46) };
    }

    int _ramo; // onde começa o último corredor em _trechos

    Ponta? Corredor(Ponta de, int passos, float curva, bool fecha = false)
    {
        _ramo = _trechos.Count;
        var saida = de.P;
        float ladeira = 0, vira = Entre(-curva, curva) / 2;
        var novos = new List<Trecho>();
        for (int i = 0; i < passos; i++)
        {
            // Desce quase sempre, com patamares e às vezes um lance para cima, e serpenteia; quanto mais íngreme, mais aberta a curva.
            ladeira = Math.Clamp(ladeira + Entre(-0.35f, 0.2f), -0.5f, 0.15f);
            if (i == passos - 1) ladeira /= 2;
            vira = Math.Clamp(vira + Entre(-curva, curva) / 2, -0.5f, 0.5f) * (1 - MathF.Abs(ladeira));
            float rumo = de.Rumo + vira;
            float largura = fecha && i == passos - 1 ? 26 : Math.Clamp(de.Largura + Entre(-5, 5), 36, 50);
            var ate = new Ponta(de.P + Para(rumo) * PassoDoCorredor, de.Piso + ladeira * PassoDoCorredor, largura,
                fecha && i == passos - 1 ? 24 : Math.Clamp(de.Altura + Entre(-5, 5), 32, 50), rumo);
            if (ate.Piso < PisoMinimo || !Coberto(ate.P, ate.Piso, ate.Largura, ate.Altura)) return null;
            if (Encosta(ate.P, ate.Largura, saida)) return null;
            novos.Add(Ligar(de, ate));
            de = ate;
        }
        _trechos.AddRange(novos);
        return de;
    }

    Ponta? Sala(Ponta de) => Sala(de, Entre(66, 92), Entre(50, 66));

    Ponta? Sala(Ponta de, float largura, float alta)
    {
        float rumo = de.Rumo + Entre(-0.4f, 0.4f);
        var centro = de.P + Para(rumo) * (largura * 0.8f);
        var eixo = Para(rumo + Entre(-1.5f, 1.5f)) * Entre(0, 34);
        if (!Coberto(centro + eixo, de.Piso, largura, alta) || !Coberto(centro - eixo, de.Piso, largura, alta)) return null;
        if (Encosta(centro, largura, null)) return null;
        _trechos.Add(new(centro - eixo, centro + eixo, de.Piso, de.Piso, largura, largura, alta, alta));
        return new(centro, de.Piso, largura, alta, rumo);
    }

    static Trecho Ligar(Ponta a, Ponta b) => new(a.P, b.P, a.Piso, b.Piso, a.Largura, b.Largura, a.Altura, b.Altura);

    static Vector2 Para(float rumo) => new(MathF.Cos(rumo), MathF.Sin(rumo));

    bool Coberto(Vector2 p, float piso, float largura, float alta)
    {
        if (Vector2.Dot(p - _face, _frente) < largura + 30 && _trechos.Count > 0 && p != _trechos[0].B) return false; // nenhum ramo volta para fora
        float teto = piso + 1.55f * alta + Cobertura;
        if (altura(p.X, p.Y) < teto) return false;
        for (int i = 0; i < 12; i++)
        {
            var q = p + Para(i * MathF.Tau / 12) * (largura * 1.2f + 14);
            if (Vector2.Dot(q - _face, _frente) < 25) continue; // na entrada o lado de fora é mesmo descoberto
            if (altura(q.X, q.Y) < piso + alta + Cobertura) return false;
        }
        return true;
    }

    /// Perto demais do que já existia antes deste ramo? Um corredor não conta o lugar de onde sai.
    bool Encosta(Vector2 p, float largura, Vector2? saida)
    {
        for (int i = 0; i < _ramo; i++)
        {
            float meia = MathF.Max(_trechos[i].LarguraA, _trechos[i].LarguraB);
            if (saida is { } s && Distancia(_trechos[i], s) < meia + 5) continue;
            if (Distancia(_trechos[i], p) < largura + meia + Parede) return true;
        }
        return false;
    }

    static float Distancia(Trecho t, Vector2 p)
    {
        var ab = t.B - t.A;
        return Vector2.Distance(p, t.A + ab * Math.Clamp(Vector2.Dot(p - t.A, ab) / MathF.Max(ab.LengthSquared(), 1e-3f), 0, 1));
    }
}
