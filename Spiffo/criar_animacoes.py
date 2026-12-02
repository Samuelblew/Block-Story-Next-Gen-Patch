"""Cria as animacoes do Spiffo para o jogo (acoes "Jogo_*"), por cima do rig do artista.

    blender.exe -b Spiffo_animacoes.blend --python criar_animacoes.py

Walk e o Spiffo_Andar_Loop do artista; Run usa as pernas do Spiffo_Correr_Loop com bracos novos. Tudo e FK nos ossos de deformacao + os controles de rosto JOY_*.
"""
import bpy
from math import radians, sin, cos, pi
from mathutils import Quaternion, Vector

sc = bpy.context.scene
arm = bpy.data.objects["metarig"]
eyes = bpy.data.objects["Eyes"]
body = bpy.data.objects["Body"]
FPS = 24
HEAD, HIP = "spine.006", "spine"
L, R = ".L", ".R"

ad = arm.animation_data or arm.animation_data_create()
ad.use_nla = False


def usar(a):
    ad.action = a
    for s in a.slots:
        if s.name_display == "metarig":
            ad.action_slot = s


# Pose base: bracos e maos na posicao media do andar do artista; resto em repouso.
if eyes.animation_data:
    eyes.animation_data.action = None
usar(bpy.data.actions["Spiffo_Andar_Loop"])
soma = {}
for f in range(1, 97, 4):
    sc.frame_set(f)
    for pb in arm.pose.bones:
        if pb.rotation_mode != "QUATERNION":
            continue
        q = pb.rotation_quaternion.copy()
        if pb.name in soma and soma[pb.name].dot(q) < 0:
            q.negate()
        soma[pb.name] = (soma[pb.name] + q) if pb.name in soma else q
BASE = {}
for n, q in soma.items():
    if n.startswith(("upper_arm", "forearm", "hand", "f_", "thumb", "Tail")):
        BASE[n] = q.normalized()
ombro = {n: arm.pose.bones[n].rotation_euler.copy() for n in ("shoulder.L", "shoulder.R")}

REST = {b.name: b.matrix_local.to_3x3().to_quaternion() for b in arm.data.bones}
USADOS = ["spine", "spine.001", "spine.002", "spine.003", "spine.004", "spine.006", "upper_arm.L", "upper_arm.R", "forearm.L",
          "forearm.R", "hand.L", "hand.R", "thigh.L", "thigh.R", "shin.L", "shin.R", "foot.L", "foot.R",
          "TailRoot", "Tail1", "Tail2", "Belly_Physic", "Belly_Low"]


def eixo(rx, ry, rz):
    """Rotacao em eixos do corpo: X = inclinar para frente, Y = abaixar braco esq., Z = girar para a esquerda."""
    return (Quaternion((0, 0, 1), radians(rz)) @ Quaternion((0, 1, 0), radians(ry)) @ Quaternion((1, 0, 0), radians(rx)))


def aplicar(pose):
    for pb in arm.pose.bones:
        pb.location = (0, 0, 0)
        pb.scale = (1, 1, 1)
        if pb.rotation_mode == "QUATERNION":
            pb.rotation_quaternion = BASE.get(pb.name, Quaternion())
        else:
            pb.rotation_euler = ombro.get(pb.name, (0, 0, 0))
    # A curva da barriga e do peito se divide em dois ossos: dobra menos a malha.
    pose = dict(pose)
    for n, vizinho, f in (("spine.001", "spine.002", 0.55), ("spine.003", "spine.004", 0.6)):
        if n in pose and vizinho not in pose:
            v = pose[n]
            pose[n] = tuple(x * f for x in v)
            pose[vizinho] = tuple(x * (1 - f) for x in v)
    for n, v in pose.items():
        if n in ("loc", "chao", "escala"):
            continue
        pb = arm.pose.bones[n]
        if n.startswith("JOY"):
            pb.location = (v[0] * 0.045, v[1] * 0.045, 0)
            continue
        r = REST[n]
        pb.rotation_quaternion = (r.inverted() @ eixo(*v) @ r) @ BASE.get(n, Quaternion())
    pb = arm.pose.bones[HIP]
    pb.location = REST[HIP].inverted() @ Vector(pose.get("loc", (0, 0, 0)))
    if "chao" in pose:   # encosta o ponto mais baixo do corpo no chao (z = chao)
        bpy.context.view_layer.update()
        e = body.evaluated_get(bpy.context.evaluated_depsgraph_get())
        m = e.to_mesh()
        z = min((e.matrix_world @ v.co).z for v in m.vertices)
        e.to_mesh_clear()
        pb.location = pb.location + REST[HIP].inverted() @ Vector((0, 0, pose["chao"] - z))


def criar(nome, quadros, ciclo=False):
    """quadros: lista (frame, pose)."""
    nome = "Jogo_" + nome
    velha = bpy.data.actions.get(nome)
    if velha:
        bpy.data.actions.remove(velha)
    a = bpy.data.actions.new(nome)
    a.use_fake_user = True
    ad.action = a
    ant = {}
    for f, pose in quadros:
        ad.action = None          # sem acao: o Blender nao desfaz a pose ao reavaliar
        aplicar(pose)
        ad.action = a
        for pb in arm.pose.bones:
            n = pb.name
            if n.startswith("JOY_") and not n.endswith("Frame"):
                pb.keyframe_insert("location", frame=f)
            elif pb.bone.use_deform and pb.rotation_mode == "QUATERNION" and (n in USADOS or n in BASE):
                q = pb.rotation_quaternion
                if n in ant and ant[n].dot(q) < 0:
                    q.negate()
                    pb.rotation_quaternion = q
                ant[n] = q.copy()
                pb.keyframe_insert("rotation_quaternion", frame=f)
            elif n.startswith("shoulder"):
                pb.keyframe_insert("rotation_euler", frame=f)
        arm.pose.bones[HIP].keyframe_insert("location", frame=f)
    a.use_frame_range = True
    a.frame_start, a.frame_end = quadros[0][0], quadros[-1][0]
    a.use_cyclic = ciclo
    print("[anim]", nome, a.frame_start, a.frame_end)


def ciclo(nome, dur, fn, passo):
    qs = [(1 + f, fn(2 * pi * f / dur)) for f in range(0, dur + 1, passo)]
    criar(nome, qs, True)


def junta(*ds):
    r = {}
    for d in ds:
        r.update(d)
    return r


NEUTRO = {"JOY_Olhos": (0, 0), "JOY_Boca": (0, 0), "JOY_Emocao": (0, 0)}
OLHOS_FECHADOS = {"JOY_Olhos": (0, -1)}
BOCA_ABERTA = {"JOY_Boca": (0, -0.8)}
BRAVO = {"JOY_Emocao": (-1, 0)}


# ---------------------------------------------------------------- Idle (4 s)
def idle(t):
    s, c = sin(2 * t), cos(t)                 # respira 2x, balanca 1x
    return {"spine.001": (1.2 * s, 0, 0), "spine.003": (-2.0 * s, 1.5 * sin(t), 0),
            HEAD: (2.0 * s, 2.5 * sin(t), 5 * sin(t)),
            "upper_arm.L": (0, -2.5 * s, 0), "upper_arm.R": (0, 2.5 * s, 0),
            "forearm.L": (0, 2 * s, 0), "forearm.R": (0, -2 * s, 0),
            "TailRoot": (3 * sin(2 * t - .6), 0, 12 * sin(t)), "Tail1": (3 * sin(2 * t - 1.2), 0, 16 * sin(t - .7)),
            "Tail2": (3 * sin(2 * t - 1.8), 0, 18 * sin(t - 1.4)),
            "Belly_Physic": (2.5 * s, 0, 0)}


dur = 96
qs = []
for f in range(0, dur + 1, 6):
    qs.append((1 + f, junta(NEUTRO, idle(2 * pi * f / dur))))
for f in (63, 65, 67):                         # pisca
    p = junta(NEUTRO, idle(2 * pi * f / dur))
    if f == 65:
        p.update(OLHOS_FECHADOS)
    qs.append((1 + f, p))
criar("Idle", sorted(qs, key=lambda x: x[0]), True)

# ---------------------------------------------------------------- ataques
PARADO = junta(NEUTRO, idle(0))
criar("Attack1", [            # patada da direita
    (1, PARADO),
    (6, junta(NEUTRO, BRAVO, {"spine.001": (-4, 0, -14), "spine.003": (-4, 0, -16), HEAD: (4, 0, 24),
        "upper_arm.R": (-20, 92, -25), "forearm.R": (0, 35, -30), "upper_arm.L": (-15, 0, 10), "thigh.L": (-12, 0, 0),
        "foot.L": (12, 0, 0), "TailRoot": (0, 0, 18), "Tail1": (0, 0, 18), "Tail2": (0, 0, 15), "chao": 0.02})),
    (9, junta(NEUTRO, BRAVO, BOCA_ABERTA, {"spine.001": (14, 0, 18), "spine.003": (10, 0, 22), HEAD: (-14, 0, -24),
        "upper_arm.R": (-82, 16, 0), "forearm.R": (-8, 0, 0), "upper_arm.L": (25, -20, 0),
        "thigh.L": (-10, 0, 0), "thigh.R": (14, 0, 0), "foot.L": (10, 0, 0), "foot.R": (-10, 0, 0),
        "TailRoot": (0, 0, -16), "Tail1": (0, 0, -8), "Tail2": (0, 0, 4), "loc": (0, -0.07, 0), "chao": 0.02})),
    (12, junta(NEUTRO, BRAVO, BOCA_ABERTA, {"spine.001": (12, 0, 24), "spine.003": (8, 0, 26), HEAD: (-10, 0, -30),
        "upper_arm.R": (-66, 8, 30), "forearm.R": (-10, 0, 12), "upper_arm.L": (28, -22, 0),
        "thigh.L": (-8, 0, 0), "thigh.R": (12, 0, 0), "foot.L": (8, 0, 0), "foot.R": (-8, 0, 0),
        "TailRoot": (0, 0, -24), "Tail1": (0, 0, -20), "Tail2": (0, 0, -14), "loc": (0, -0.07, 0), "chao": 0.02})),
    (20, PARADO)])

criar("Attack2", [            # pulo com as duas patas
    (1, PARADO),
    (6, junta(NEUTRO, BRAVO, {"spine.001": (16, 0, 0), "spine.003": (8, 0, 0), HEAD: (-18, 0, 0),
        "upper_arm.L": (40, 0, 0), "upper_arm.R": (40, 0, 0), "thigh.L": (-34, 0, 0), "thigh.R": (-34, 0, 0),
        "shin.L": (54, 0, 0), "shin.R": (54, 0, 0), "foot.L": (-20, 0, 0), "foot.R": (-20, 0, 0),
        "TailRoot": (-18, 0, 0), "Tail1": (-12, 0, 0), "chao": 0.02})),
    (10, junta(NEUTRO, BRAVO, BOCA_ABERTA, {"spine.001": (-10, 0, 0), "spine.003": (-10, 0, 0), HEAD: (6, 0, 0),
        "upper_arm.L": (0, -115, 0), "upper_arm.R": (0, 115, 0), "thigh.L": (18, 0, 0), "thigh.R": (18, 0, 0),
        "shin.L": (20, 0, 0), "shin.R": (20, 0, 0), "foot.L": (25, 0, 0), "foot.R": (25, 0, 0),
        "TailRoot": (22, 0, 0), "Tail1": (18, 0, 0), "Tail2": (14, 0, 0), "chao": 0.24, "loc": (0, -0.05, 0)})),
    (14, junta(NEUTRO, BRAVO, BOCA_ABERTA, {"spine.001": (22, 0, 0), "spine.003": (16, 0, 0), HEAD: (-28, 0, 0),
        "upper_arm.L": (-55, -20, -30), "upper_arm.R": (-55, 20, 30), "thigh.L": (-28, 0, 0), "thigh.R": (-28, 0, 0),
        "shin.L": (44, 0, 0), "shin.R": (44, 0, 0), "foot.L": (-16, 0, 0), "foot.R": (-16, 0, 0),
        "TailRoot": (-20, 0, 0), "Tail1": (-18, 0, 0), "Tail2": (-10, 0, 0), "chao": 0.02, "loc": (0, -0.10, 0)})),
    (17, junta(NEUTRO, BRAVO, {"spine.001": (18, 0, 0), "spine.003": (10, 0, 0), HEAD: (-20, 0, 0),
        "upper_arm.L": (-35, -8, -18), "upper_arm.R": (-35, 8, 18), "thigh.L": (-20, 0, 0), "thigh.R": (-20, 0, 0),
        "shin.L": (32, 0, 0), "shin.R": (32, 0, 0), "foot.L": (-12, 0, 0), "foot.R": (-12, 0, 0), "chao": 0.02,
        "loc": (0, -0.08, 0)})),
    (25, PARADO)])

# ---------------------------------------------------------------- reacao a golpe
criar("Hit", [
    (1, PARADO),
    (4, junta(NEUTRO, OLHOS_FECHADOS, BOCA_ABERTA, {"spine.001": (-16, 0, 10), "spine.003": (-12, 0, 8), HEAD: (22, 10, -10),
        "upper_arm.L": (-30, -45, 0), "upper_arm.R": (-30, 45, 0), "thigh.L": (10, 0, 0), "foot.L": (-10, 0, 0),
        "TailRoot": (16, 0, 0), "Tail1": (16, 0, 0), "Tail2": (12, 0, 0), "chao": 0.02, "loc": (0, 0.05, 0)})),
    (7, junta(NEUTRO, OLHOS_FECHADOS, {"spine.001": (-8, 0, 5), "spine.003": (-5, 0, 4), HEAD: (4, 5, -6),
        "upper_arm.L": (-14, -20, 0), "upper_arm.R": (-14, 20, 0), "TailRoot": (-6, 0, 0), "chao": 0.02, "loc": (0, 0.03, 0)})),
    (14, PARADO)])

# ---------------------------------------------------------------- morte (cai de costas e fica)
DEITADO = {"spine": (-82, 0, 0), "spine.001": (-4, 0, 0), "spine.003": (-4, 0, 0), HEAD: (12, 0, 14),
           "upper_arm.L": (0, -62, -10), "upper_arm.R": (0, 58, 14), "thigh.L": (-22, 0, 8), "thigh.R": (-10, 0, -10),
           "shin.L": (14, 0, 0), "foot.L": (30, 0, 0), "foot.R": (24, 0, 0),
           "TailRoot": (62, 0, 22), "Tail1": (14, 0, 26), "Tail2": (8, 0, 24)}
criar("Death", [
    (1, PARADO),
    (5, junta(NEUTRO, OLHOS_FECHADOS, BOCA_ABERTA, {"spine.001": (-12, 0, 0), "spine.003": (-10, 0, 0), HEAD: (18, 0, 0),
        "upper_arm.L": (-20, -50, 0), "upper_arm.R": (-20, 50, 0), "TailRoot": (12, 0, 0), "chao": 0.02})),
    (10, junta(NEUTRO, OLHOS_FECHADOS, BOCA_ABERTA, {"spine": (-12, 6, 0), "spine.001": (10, 0, 0), HEAD: (12, -12, 0),
        "upper_arm.L": (-10, -30, 0), "upper_arm.R": (-10, 30, 0), "thigh.L": (8, 0, 0), "thigh.R": (4, 0, 0),
        "TailRoot": (6, 0, 10), "chao": 0.02})),
    (16, junta(NEUTRO, OLHOS_FECHADOS, BOCA_ABERTA, {"spine": (-48, 0, 0), "spine.001": (-2, 0, 0), HEAD: (26, 0, 4),
        "upper_arm.L": (-30, -75, 0), "upper_arm.R": (-30, 75, 0), "thigh.L": (-28, 0, 4), "thigh.R": (-20, 0, -4),
        "TailRoot": (42, 0, 12), "Tail1": (10, 0, 14), "Tail2": (6, 0, 12), "chao": 0.02, "loc": (0, 0.12, 0)})),
    (20, junta(NEUTRO, OLHOS_FECHADOS, DEITADO, {"chao": 0.0, "loc": (0, 0.28, 0)})),
    (23, junta(NEUTRO, OLHOS_FECHADOS, DEITADO, {"spine": (-76, 0, 0), HEAD: (22, 0, 14), "thigh.L": (-32, 0, 8),
        "upper_arm.L": (-12, -55, -10), "upper_arm.R": (-12, 50, 14), "chao": 0.03, "loc": (0, 0.28, 0)})),
    (27, junta(NEUTRO, OLHOS_FECHADOS, DEITADO, {"chao": 0.0, "loc": (0, 0.28, 0)})),
    (36, junta(NEUTRO, OLHOS_FECHADOS, DEITADO, {"chao": 0.0, "loc": (0, 0.28, 0)}))])

# ---------------------------------------------------------------- pulo
criar("Jump", [
    (1, PARADO),
    (5, junta(NEUTRO, {"spine.001": (14, 0, 0), HEAD: (-12, 0, 0), "upper_arm.L": (35, 0, 0), "upper_arm.R": (35, 0, 0),
        "thigh.L": (-34, 0, 0), "thigh.R": (-34, 0, 0), "shin.L": (54, 0, 0), "shin.R": (54, 0, 0),
        "foot.L": (-20, 0, 0), "foot.R": (-20, 0, 0), "TailRoot": (-14, 0, 0), "chao": 0.02})),
    (9, junta(NEUTRO, BOCA_ABERTA, {"spine.001": (-6, 0, 0), HEAD: (-4, 0, 0), "upper_arm.L": (0, -95, 0),
        "upper_arm.R": (0, 95, 0), "thigh.L": (16, 0, 0), "thigh.R": (16, 0, 0), "foot.L": (28, 0, 0), "foot.R": (28, 0, 0),
        "TailRoot": (-20, 0, 0), "Tail1": (-14, 0, 0), "loc": (0, 0, 0.16)})),
    (14, junta(NEUTRO, {"spine.001": (4, 0, 0), "upper_arm.L": (0, -70, 0), "upper_arm.R": (0, 70, 0),
        "thigh.L": (-24, 0, 0), "thigh.R": (-14, 0, 0), "shin.L": (30, 0, 0), "shin.R": (22, 0, 0),
        "TailRoot": (18, 0, 0), "Tail1": (14, 0, 0), "loc": (0, 0, 0.20)})),
    (18, junta(NEUTRO, {"spine.001": (12, 0, 0), HEAD: (-8, 0, 0), "upper_arm.L": (-12, -30, 0), "upper_arm.R": (-12, 30, 0),
        "thigh.L": (-28, 0, 0), "thigh.R": (-28, 0, 0), "shin.L": (44, 0, 0), "shin.R": (44, 0, 0),
        "foot.L": (-16, 0, 0), "foot.R": (-16, 0, 0), "TailRoot": (-10, 0, 0), "chao": 0.02})),
    (24, PARADO)])


# ---------------------------------------------------------------- nado
def nado(t):
    k = sin(t)
    return junta(NEUTRO, {"spine": (58, 0, 5 * k), "spine.003": (-6, 0, -4 * k), HEAD: (-44, 0, 0),
        "upper_arm.L": (-70 + 34 * sin(t), -45, 0), "upper_arm.R": (-70 - 34 * sin(t), 45, 0),
        "forearm.L": (0, 10 + 10 * cos(t), 0), "forearm.R": (0, -10 + 10 * cos(t), 0),
        "thigh.L": (14 + 24 * sin(2 * t), 0, 0), "thigh.R": (14 - 24 * sin(2 * t), 0, 0),
        "shin.L": (12 - 10 * sin(2 * t), 0, 0), "shin.R": (12 + 10 * sin(2 * t), 0, 0),
        "foot.L": (45, 0, 0), "foot.R": (45, 0, 0),
        "TailRoot": (8, 0, 20 * sin(t - .5)), "Tail1": (0, 0, 24 * sin(t - 1.2)), "Tail2": (0, 0, 26 * sin(t - 1.9)),
        "loc": (0, 0.10, 0.12 + 0.02 * sin(2 * t))})


ciclo("Swim", 24, nado, 3)


def boia(t):
    return junta(NEUTRO, {"spine": (12, 3 * sin(t), 0), "spine.003": (3 * sin(t), 0, 0), HEAD: (-10 + 2 * sin(t), 0, 4 * sin(t)),
        "upper_arm.L": (-15, -48 - 16 * sin(2 * t), 0), "upper_arm.R": (-15, 48 + 16 * sin(2 * t), 0),
        "hand.L": (0, 14 * cos(2 * t), 0), "hand.R": (0, -14 * cos(2 * t), 0),
        "thigh.L": (-8 + 20 * sin(2 * t), 0, 0), "thigh.R": (-8 - 20 * sin(2 * t), 0, 0),
        "shin.L": (20 - 12 * sin(2 * t), 0, 0), "shin.R": (20 + 12 * sin(2 * t), 0, 0),
        "foot.L": (20, 0, 0), "foot.R": (20, 0, 0),
        "TailRoot": (10, 0, 14 * sin(t)), "Tail1": (0, 0, 16 * sin(t - .7)), "Tail2": (0, 0, 18 * sin(t - 1.4)),
        "loc": (0, 0, 0.06 + 0.03 * sin(t))})


ciclo("Swim idle", 48, boia, 4)

# ---------------------------------------------------------------- comemorar (pet feliz)
qs = [(1, PARADO)]
for i in range(2):
    o = 1 + i * 20
    lado = 1 if i == 0 else -1
    qs += [(o + 5, junta(NEUTRO, {"spine.001": (10, 0, 0), HEAD: (-6, 0, 0), "upper_arm.L": (20, -10, 0), "upper_arm.R": (20, 10, 0),
            "thigh.L": (-28, 0, 0), "thigh.R": (-28, 0, 0), "shin.L": (44, 0, 0), "shin.R": (44, 0, 0),
            "foot.L": (-16, 0, 0), "foot.R": (-16, 0, 0), "TailRoot": (-8, 0, 0), "chao": 0.02})),
           (o + 10, junta(NEUTRO, BOCA_ABERTA, OLHOS_FECHADOS, {"JOY_Emocao": (1, 0), "spine.003": (-6, 6 * lado, 0),
            HEAD: (-2, 14 * lado, 0), "upper_arm.L": (0, -128, 0), "upper_arm.R": (0, 128, 0), "forearm.L": (0, -20, 0),
            "forearm.R": (0, 20, 0), "thigh.L": (6, 0, 0), "thigh.R": (6, 0, 0), "foot.L": (24, 0, 0), "foot.R": (24, 0, 0),
            "TailRoot": (-16, 0, 20 * lado), "Tail1": (-8, 0, 20 * lado), "Tail2": (0, 0, 16 * lado), "loc": (0, 0, 0.17)})),
           (o + 15, junta(NEUTRO, BOCA_ABERTA, {"JOY_Emocao": (1, 0), "spine.001": (8, 0, 0), HEAD: (-4, 0, 0),
            "upper_arm.L": (0, -90, 0), "upper_arm.R": (0, 90, 0), "thigh.L": (-22, 0, 0), "thigh.R": (-22, 0, 0),
            "shin.L": (34, 0, 0), "shin.R": (34, 0, 0), "foot.L": (-12, 0, 0), "foot.R": (-12, 0, 0),
            "TailRoot": (8, 0, 0), "chao": 0.02}))]
qs.append((46, PARADO))
criar("Taunt", qs)

# ---------------------------------------------------------------- acenar sorrindo (perto do jogador)
SORRISO = {"JOY_Emocao": (0, 1), "JOY_Boca": (0, -0.55)}


def aceno(antebraco, mao, k):
    return junta(NEUTRO, SORRISO, {"spine.003": (0, -4, 0), HEAD: (3, -5 + 2 * k, 0),
        "upper_arm.R": (-30, 98, 0), "forearm.R": (0, antebraco, 0), "hand.R": (0, mao, 0),
        "upper_arm.L": (4, -4, 0), "TailRoot": (6, 0, 12 * k), "Tail1": (4, 0, 14 * k), "Tail2": (0, 0, 14 * k)})


qs = [(1, PARADO), (5, junta(PARADO, SORRISO))]
for i, k in enumerate((1, -1, 1, -1, 1, -1)):
    qs.append((11 + i * 6, aceno(-8 + 24 * k, 14 * k, k)))
qs += [(50, junta(PARADO, SORRISO)), (58, PARADO)]
criar("Wave", qs)

# Walk: copia da acao do artista, so com o nome do jogo
for nome, fonte in (("Walk", "Spiffo_Andar_Loop"),):
    if bpy.data.actions.get("Jogo_" + nome):
        bpy.data.actions.remove(bpy.data.actions["Jogo_" + nome])
    c = bpy.data.actions[fonte].copy()
    c.name = "Jogo_" + nome
    c.use_fake_user = True
    c.use_frame_range = True
    c.frame_start, c.frame_end = bpy.data.actions[fonte].frame_range
    c.use_cyclic = True

# Run: pernas, tronco e cauda do correr do artista; bracos balancando com as pernas e rosto neutro
usar(bpy.data.actions["Spiffo_Correr_Loop"])
COPIA = ["spine", "spine.001", "spine.002", "spine.003", "spine.004", "spine.005", "spine.006", "thigh.L", "thigh.R",
         "shin.L", "shin.R", "foot.L", "foot.R", "toe.L", "toe.R", "TailRoot", "Tail1", "Tail2", "Belly_Physic"]
quadros = []
for f in range(1, 18):
    sc.frame_set(f)
    q = {n: arm.pose.bones[n].rotation_quaternion.copy() for n in COPIA}
    passo = {}
    for lado in (L, R):
        pb = arm.pose.bones["thigh" + lado]
        d = pb.tail - pb.head
        passo[lado] = -d.y / d.length
    quadros.append((q, arm.pose.bones[HIP].location.copy(), passo))
meio = {l: (max(k[2][l] for k in quadros) + min(k[2][l] for k in quadros)) / 2 for l in (L, R)}
amp = {l: max(1e-3, (max(k[2][l] for k in quadros) - min(k[2][l] for k in quadros)) / 2) for l in (L, R)}
if bpy.data.actions.get("Jogo_Run"):
    bpy.data.actions.remove(bpy.data.actions["Jogo_Run"])
run = bpy.data.actions.new("Jogo_Run")
run.use_fake_user = True
ad.action = run
ant = {}
for i in range(17):
    q, loc, passo = quadros[i % 16]
    ad.action = None
    pl = (passo[R] - meio[R]) / amp[R]           # braco esquerdo vai com a perna direita
    pr = (passo[L] - meio[L]) / amp[L]
    aplicar(junta(NEUTRO, {"upper_arm.L": (-42 * pl + 6, -14, 0), "upper_arm.R": (-42 * pr + 6, 14, 0),
                           "forearm.L": (0, 0, -42 - 14 * pl), "forearm.R": (0, 0, 42 + 14 * pr)}))
    for n, v in q.items():
        arm.pose.bones[n].rotation_quaternion = v
    r = REST["spine.001"]                         # inclina o tronco para frente
    arm.pose.bones["spine.001"].rotation_quaternion = (r.inverted() @ eixo(8, 0, 0) @ r) @ q["spine.001"]
    arm.pose.bones[HIP].location = loc
    ad.action = run
    for pb in arm.pose.bones:
        n = pb.name
        if n.startswith("JOY_") and not n.endswith("Frame"):
            pb.keyframe_insert("location", frame=1 + i)
        elif n in COPIA or n in BASE or n in USADOS:
            w = pb.rotation_quaternion.copy()
            if n in ant and ant[n].dot(w) < 0:
                w.negate()
                pb.rotation_quaternion = w
            ant[n] = w
            pb.keyframe_insert("rotation_quaternion", frame=1 + i)
        elif n.startswith("shoulder"):
            pb.keyframe_insert("rotation_euler", frame=1 + i)
    arm.pose.bones[HIP].keyframe_insert("location", frame=1 + i)
run.use_frame_range = True
run.frame_start, run.frame_end = 1, 17
run.use_cyclic = True
usar(bpy.data.actions["Caminhada.001"])
bpy.ops.wm.save_as_mainfile(filepath=bpy.data.filepath)
print("[anim] salvo")
