using UnityEngine;

// Spiffo perto do jogador: os olhos seguem o jogador e, as vezes, ele vira a cabeca, sorri e
// acena (clipe "Wave", numa camada por cima das animacoes da IA).
internal sealed class SpiffoGreet : MonoBehaviour
{
    private const float EyeRange = 8f;      // os olhos seguem
    private const float GreetRange = 4.5f;  // conta o tempo para acenar
    private const float EyeYaw = 7f, EyePitch = 4.5f;   // graus em volta do centro da cabeca
    private const float HeadYaw = 55f, HeadPitch = 25f;

    private Animation anim;
    private Transform art, head;
    private readonly Transform[] eyes = new Transform[2];
    private BehaviourController brain;
    private AICharacterMotor motor;
    private Health health;
    private bool pet;

    private float near, nextWave, greetUntil, eyeWeight, headWeight;
    private bool waving;
    private readonly Bone headBone = new Bone();
    private readonly Bone[] eyeBones = { new Bone(), new Bone() };

    // A animacao reescreve os ossos todo quadro; se um dia nao reescrever (clipe parado),
    // parte da pose guardada para o giro nao se acumular.
    private sealed class Bone
    {
        private Quaternion baseRot, lastRot;
        private Vector3 basePos, lastPos;
        private bool has;

        public void Begin(Transform t)
        {
            if (has && t.localRotation == lastRot && t.localPosition == lastPos)
            {
                t.localRotation = baseRot;
                t.localPosition = basePos;
            }
            baseRot = t.localRotation;
            basePos = t.localPosition;
        }

        public void End(Transform t)
        {
            lastRot = t.localRotation;
            lastPos = t.localPosition;
            has = true;
        }
    }

    public static void Attach(GameObject mob, GameObject artRoot, Animation a)
    {
        if (a == null || a.GetClip("Wave") == null || mob.GetComponent<SpiffoGreet>() != null)
            return;
        var g = mob.AddComponent<SpiffoGreet>();
        g.anim = a;
        g.art = artRoot.transform;
        g.brain = mob.GetComponent<BehaviourController>();
        g.motor = mob.GetComponent<AICharacterMotor>();
        g.health = mob.GetComponent<Health>();
        g.pet = g.health is PetHealth;
        foreach (Transform t in artRoot.GetComponentsInChildren<Transform>(true))
        {
            if (t.name == "spine.006") g.head = t;
            else if (t.name == "Blink.L") g.eyes[0] = t;
            else if (t.name == "Blink.R") g.eyes[1] = t;
        }
        a["Wave"].layer = 2;
        a["Wave"].wrapMode = WrapMode.ClampForever;
        g.nextWave = Time.time + Random.Range(2f, 6f);
    }

    private void LateUpdate()
    {
        if (anim == null || art == null || head == null || health == null)
            return;
        Camera cam = Camera.main;
        bool calm = cam != null && !health.IsDead() && !health.angry && (brain == null || brain.mobType == BehaviourController.MobType.Pet || !brain.IsInFight());
        Vector3 target = cam != null ? cam.transform.position : head.position;
        float dist = (target - head.position).magnitude;

        UpdateWave(calm, dist, target);

        // Direcao do jogador nos eixos do corpo.
        Vector3 local = art.InverseTransformDirection(target - head.position);
        float yaw = Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg;
        float pitch = -Mathf.Atan2(local.y, new Vector2(local.x, local.z).magnitude) * Mathf.Rad2Deg;
        bool front = Mathf.Abs(yaw) < 100f;
        float dt = Time.deltaTime * 4f;
        headWeight = Mathf.MoveTowards(headWeight, calm && front && Time.time < greetUntil ? 1f : 0f, dt * 0.6f);
        eyeWeight = Mathf.MoveTowards(eyeWeight, calm && front && dist < EyeRange ? 1f : 0f, dt);

        headBone.Begin(head);
        for (int i = 0; i < 2; i++)
            if (eyes[i] != null) eyeBones[i].Begin(eyes[i]);

        float hw = Mathf.SmoothStep(0f, 1f, headWeight);
        float hy = Mathf.Clamp(yaw, -HeadYaw, HeadYaw) * hw, hp = Mathf.Clamp(pitch, 0f, HeadPitch) * hw;   // a cabeca nunca vira para cima; so os olhos
        Quaternion turn = Quaternion.AngleAxis(hy, art.up) * Quaternion.AngleAxis(hp, art.right);
        if (hw > 0f)
            head.rotation = turn * head.rotation;

        if (eyeWeight > 0f && eyes[0] != null && eyes[1] != null)
        {
            // Os olhos deslizam no rosto, em volta do centro da cabeca, o quanto falta para o jogador.
            float ey = Mathf.Clamp((yaw - hy) / 35f, -1f, 1f) * EyeYaw * eyeWeight;
            float ep = Mathf.Clamp((pitch - hp) / 30f, -1f, 1f) * EyePitch * eyeWeight;
            Quaternion look = Quaternion.AngleAxis(ey, turn * art.up) * Quaternion.AngleAxis(ep, turn * art.right);
            Vector3 pivot = (eyes[0].position + eyes[1].position) * 0.5f - turn * art.forward * (0.25f * art.lossyScale.y);
            foreach (Transform e in eyes)
            {
                e.position = pivot + look * (e.position - pivot);
                e.rotation = look * e.rotation;
            }
        }
        headBone.End(head);
        for (int i = 0; i < 2; i++)
            if (eyes[i] != null) eyeBones[i].End(eyes[i]);
    }

    private void UpdateWave(bool calm, float dist, Vector3 target)
    {
        AnimationState st = anim["Wave"];
        if (st == null)
            return;
        Vector3 v = motor != null ? motor.movement.velocity : Vector3.zero;
        v.y = 0f;
        bool still = v.sqrMagnitude < 0.2f;
        if (waving)
        {
            bool over = st.time >= st.length - 0.3f;
            if (over || !calm || dist > GreetRange * 1.8f)
            {
                waving = false;
                anim.Blend("Wave", 0f, over ? 0.3f : 0.15f);
                greetUntil = calm && over ? Time.time + 1.5f : 0f;
                nextWave = Time.time + (pet ? Random.Range(40f, 80f) : Random.Range(18f, 35f));
                near = 0f;
                return;
            }
            // Fica parado, de frente para o jogador.
            Vector3 flat = target - transform.position;
            flat.y = 0f;
            if (motor != null && flat.sqrMagnitude > 0.01f)
            {
                motor.lookat = Quaternion.LookRotation(flat);
                motor.SetInputMoveDirection(3, Vector3.zero);
            }
            return;
        }
        if (st.enabled && st.weight <= 0.001f)
            anim.Stop("Wave");
        near = calm && still && dist < GreetRange ? near + Time.deltaTime : 0f;
        if (near < 3f || Time.time < nextWave)
            return;
        waving = true;
        st.time = 0f;
        st.speed = 1f;
        anim.CrossFade("Wave", 0.25f);
        greetUntil = Time.time + st.length + 1.5f;
    }
}
