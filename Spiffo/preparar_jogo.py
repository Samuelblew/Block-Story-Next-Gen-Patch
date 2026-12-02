"""Prepara o Spiffo para o Block Story (rodar em segundo plano, nunca salva o original):

    blender.exe -b Spiffo.blend --python preparar_jogo.py

- tira cabelo, widgets do rig, camera, luz (a malha auxiliar "Body Invisible" fica so
  como alvo do Shrinkwrap dos olhos e nao vai para o FBX);
- reduz o corpo para ~ALVO_VERTICES (Decimate antes da Armature);
- junta as faces do material "Lijn" (contorno do Cycles) no material do corpo;
- assa a cor final do Ucupaint numa textura unica (Spiffo_Albedo.png);
- converte rosto (JOY_*), restricoes e piscar em ossos simples e exporta Spiffo.fbx com
  as acoes Jogo_* (Idle, Walk...);
- salva a copia processada como Jogo/Spiffo_jogo.blend.
"""
import os
import bpy

AQUI = os.path.dirname(bpy.data.filepath)
SAIDA = os.path.join(AQUI, "Jogo")
os.makedirs(SAIDA, exist_ok=True)
ALVO_VERTICES = 47000          # corpo; com olhos/dentes/lingua fica ~50 mil
TEX = 2048

log = []
def P(*a):
    s = " ".join(str(x) for x in a)
    log.append(s)
    print("[preparar]", s)

# 1. Fora do jogo
for nome in ["Coco hair", "Camera", "Sun", "Empty"] + [o.name for o in bpy.data.objects if o.name.startswith("WGT_")]:
    o = bpy.data.objects.get(nome)
    if o:
        bpy.data.objects.remove(o, do_unlink=True)
        P("removido", nome)

# "Body Invisible" fica (fora do FBX): os olhos sao achatados sobre ele por Shrinkwrap.
aux = bpy.data.objects.get("Body Invisible")
if aux:
    aux.hide_viewport = False
    aux.hide_set(False)

body = bpy.data.objects["Body"]
arm = bpy.data.objects["metarig"]

# 2. Pose de repouso (T-pose) em tudo
for a in (o for o in bpy.data.objects if o.type == "ARMATURE"):
    a.data.pose_position = "REST"
    if a.animation_data:
        a.animation_data.action = None

# 2b. Contorno do Blender (casca por Geometry Nodes): o jogo faz o proprio contorno
for m in list(body.modifiers):
    if m.type == "NODES":
        P("modificador de contorno removido:", m.name)
        body.modifiers.remove(m)

# 3. Faces do contorno -> material do corpo
lijn = body.material_slots.find("Lijn")
if lijn >= 0:
    for p in body.data.polygons:
        if p.material_index == lijn:
            p.material_index = 0
    P("faces do contorno movidas para o material Body")

# 4. Reduzir o corpo (Decimate antes da Armature, aplicado)
bpy.context.view_layer.objects.active = body
for o in bpy.context.view_layer.objects:
    o.select_set(o == body)
antes = len(body.data.vertices)
if antes > ALVO_VERTICES:
    dec = body.modifiers.new("Reduzir", "DECIMATE")
    dec.decimate_type = "COLLAPSE"
    dec.ratio = ALVO_VERTICES / antes
    dec.use_collapse_triangulate = False
    while body.modifiers[0] != dec:
        bpy.ops.object.modifier_move_up(modifier=dec.name)
    bpy.ops.object.modifier_apply(modifier=dec.name)
P("corpo:", antes, "->", len(body.data.vertices), "vertices,",
  sum(len(p.vertices) - 2 for p in body.data.polygons), "triangulos")

# 5. Assar a cor final (saida Color do Ucupaint) numa textura
img = bpy.data.images.new("Spiffo_Albedo", TEX, TEX, alpha=False)
mat = bpy.data.materials["Body"]
nt = mat.node_tree
uc = nt.nodes["Group"]                       # "Ucupaint Body"
out = next(n for n in nt.nodes if n.bl_idname == "ShaderNodeOutputMaterial")
emi = nt.nodes.new("ShaderNodeEmission")
nt.links.new(uc.outputs["Color"], emi.inputs["Color"])
for l in list(out.inputs["Surface"].links):
    nt.links.remove(l)
nt.links.new(emi.outputs["Emission"], out.inputs["Surface"])
tex_node = nt.nodes.new("ShaderNodeTexImage")
tex_node.image = img
nt.nodes.active = tex_node
sc = bpy.context.scene
sc.render.engine = "CYCLES"
sc.cycles.device = "CPU"
sc.cycles.samples = 1
sc.render.bake.margin = 8
bpy.ops.object.bake(type="EMIT")
caminho = os.path.join(SAIDA, "Spiffo_Albedo.png")
img.filepath_raw = caminho
img.file_format = "PNG"
img.save()
P("textura assada:", caminho)

# 6. Materiais simples para exportar (o shader do jogo usa a textura/cor)
for n in list(nt.nodes):
    if n not in (out, tex_node):
        nt.nodes.remove(n)
bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
nt.links.new(tex_node.outputs["Color"], bsdf.inputs["Base Color"])
nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
mat.name = "Spiffo_Corpo"

# 7. Olhos: forma ja achatada no rosto (shrinkwrap), presos a um osso de piscar por olho
from mathutils import Matrix, Vector
bpy.context.view_layer.update()
dg = bpy.context.evaluated_depsgraph_get()
olhos = {}
for nome, osso in (("Sphere", "Blink.R"), ("Sphere.L", "Blink.L")):
    o = bpy.data.objects[nome]
    e = o.evaluated_get(dg)
    mw = e.matrix_world.copy()
    me = bpy.data.meshes.new_from_object(e, preserve_all_data_layers=True, depsgraph=dg)
    me.transform(mw)
    vs = [v.co for v in me.vertices]
    olhos[osso] = (sum(vs, Vector()) / len(vs), o, me)
for osso, (c, o, me) in olhos.items():
    o.modifiers.clear()
    o.parent = None
    o.data = me
    o.matrix_world = Matrix()
    o.vertex_groups.clear()
    g = o.vertex_groups.new(name=osso)
    g.add(range(len(me.vertices)), 1.0, "REPLACE")

# 8. Esqueleto do jogo: so ossos que deformam, sem restricoes
bpy.ops.object.select_all(action="DESELECT")
rig_data = bpy.data.armatures.new("Spiffo_rig")
rig = bpy.data.objects.new("Spiffo_rig", rig_data)
bpy.context.scene.collection.objects.link(rig)
rig.matrix_world = arm.matrix_world
bpy.context.view_layer.objects.active = rig
rig.select_set(True)
bpy.ops.object.mode_set(mode="EDIT")
deforma = [b for b in arm.data.bones if b.use_deform]
pai = {}
for b in deforma:
    n = rig_data.edit_bones.new(b.name)
    n.head, n.tail = b.head_local, b.tail_local
    n.matrix = b.matrix_local
    n.length = b.length
for b in deforma:
    q = b.parent
    while q and not q.use_deform:
        q = q.parent
    pai[b.name] = q.name if q else (None if b.name == "spine" else "spine.006")
for osso, (c, o, me) in olhos.items():
    n = rig_data.edit_bones.new(osso)
    lc = arm.matrix_world.inverted() @ c
    n.head, n.tail = lc, lc + Vector((0, 0, 0.05))
    pai[osso] = "spine.006"
for n, q in pai.items():
    if q:
        rig_data.edit_bones[n].parent = rig_data.edit_bones[q]
bpy.ops.object.mode_set(mode="OBJECT")
for o in bpy.data.objects:
    if o.type == "MESH" and o.name != "Body Invisible":
        mw = o.matrix_world.copy()
        for m in list(o.modifiers):
            if m.type == "ARMATURE":
                o.modifiers.remove(m)
        o.parent = rig
        o.matrix_world = mw
        o.modifiers.new("Armature", "ARMATURE").object = rig
P("esqueleto do jogo:", len(rig_data.bones), "ossos")

# 9. Assa as acoes Jogo_* no esqueleto do jogo
arm.data.pose_position = "POSE"
ad = arm.animation_data
ad.use_nla = False
ordem = [b.name for b in rig_data.bones]          # pais antes dos filhos
repouso = {b.name: b.matrix_local.copy() for b in rig_data.bones}
jogo = sorted(x.name for x in bpy.data.actions if x.name.startswith("Jogo_"))
novas = []
for nome in jogo:
    src = bpy.data.actions[nome]
    f0, f1 = (int(x) for x in src.frame_range)
    for pb in arm.pose.bones:
        pb.matrix_basis.identity()
    ad.action = src
    for sl in src.slots:
        if sl.name_display == "metarig":
            ad.action_slot = sl
    bases = []
    for f in range(f0, f1 + 1):
        sc.frame_set(f)
        pose = {b.name: arm.pose.bones[b.name].matrix.copy() for b in deforma}
        j = arm.pose.bones["JOY_Olhos"].location.y
        for osso, lado in (("Blink.R", "JOY_Olho.R"), ("Blink.L", "JOY_Olho.L")):
            fecha = min(1.0, abs(arm.pose.bones[lado].location.y + j) / 0.045)   # piscar ou feliz
            pose[osso] = (pose["spine.006"] @ repouso["spine.006"].inverted() @ repouso[osso]
                          @ Matrix.Diagonal((1, 1 - 0.9 * fecha, 1, 1)))
        q = {}
        for n in ordem:
            pr, pp = (repouso[pai[n]], pose[pai[n]]) if pai[n] else (Matrix(), Matrix())
            q[n] = (pr.inverted() @ repouso[n]).inverted() @ (pp.inverted() @ pose[n])
        bases.append(q)
    ciclo = src.use_cyclic
    if ciclo:                                     # fecha o ciclo: ultimas 6 poses deslizam ate a primeira
        k = min(6, len(bases) - 1)
        for i in range(k):
            t = (i + 1) / k
            x = bases[len(bases) - k + i]
            for n in ordem:
                x[n] = x[n].lerp(bases[0][n], t)
    novas.append((nome[5:], ciclo, bases))
for x in list(bpy.data.actions):
    bpy.data.actions.remove(x)
rig.animation_data_create()
for nome, ciclo, bases in novas:
    a = bpy.data.actions.new(nome)
    a.use_fake_user = True
    rig.animation_data.action = a
    ant = {}
    for f, q in enumerate(bases):
        for n in ordem:
            pb = rig.pose.bones[n]
            pb.rotation_mode = "QUATERNION"
            l, r, e = q[n].decompose()
            if n in ant and ant[n].dot(r) < 0:
                r.negate()
            ant[n] = r.copy()
            pb.location, pb.rotation_quaternion, pb.scale = l, r, e
            pb.keyframe_insert("location", frame=f)
            pb.keyframe_insert("rotation_quaternion", frame=f)
            pb.keyframe_insert("scale", frame=f)
    P("acao", nome, len(bases) - 1, "quadros", "(repete)" if ciclo else "")
sc.render.fps = 24

# 10. Exportar FBX
for nome in ("metarig", "Eyes", "Body Invisible"):
    bpy.data.objects.remove(bpy.data.objects[nome], do_unlink=True)
exportar = [o for o in bpy.data.objects if o.type == "MESH" or o == rig]
bpy.context.view_layer.update()
for o in list(bpy.context.view_layer.objects):
    if o is not None:
        o.select_set(o in exportar)
fbx = os.path.join(SAIDA, "Spiffo.fbx")
bpy.ops.export_scene.fbx(
    filepath=fbx, use_selection=True, object_types={"ARMATURE", "MESH"},
    use_armature_deform_only=False, add_leaf_bones=False, bake_anim=True,
    bake_anim_use_all_bones=True, bake_anim_use_nla_strips=False, bake_anim_use_all_actions=True,
    bake_anim_force_startend_keying=True, bake_anim_simplify_factor=0.0,
    apply_scale_options="FBX_SCALE_ALL", axis_forward="-Z", axis_up="Y",
    mesh_smooth_type="FACE", use_mesh_modifiers=True, path_mode="COPY", embed_textures=False)
P("fbx:", fbx, os.path.getsize(fbx) // 1024, "KB")
open(os.path.join(SAIDA, "relatorio.txt"), "w", encoding="utf-8").write("\n".join(log))
bpy.ops.wm.save_as_mainfile(filepath=os.path.join(SAIDA, "Spiffo_jogo.blend"), copy=True)
