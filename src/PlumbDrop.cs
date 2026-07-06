using System.Collections.Generic;
using UnityEngine;

// PLUMB DROP — one-finger helix drop (Helix Jump-style), but the core is PRECISION, not survival.
// Rotate the spiral tower so the bouncing ball threads the GAP in each ring. Every gap has a bright
// gold CENTER PIP: drop DEAD-CENTER through it (align the pip to the plumb line) for a PERFECT (big
// score + rising chime + gold pulse); pass off-center for a plain OK (no bonus, streak resets).
// Chain PERFECTs to fill the FLOW meter -> FLOW STATE: the ball ignites gold, score doubles, the
// tower answers faster and a trail streams behind you. Land on a dark DANGER arc = WIPEOUT. Landing
// on a normal ring just bounces you (safe) but breaks the streak. Endless descent; the deeper you
// go the tighter the gaps and the more danger, but the PERFECT window stays the same width — pure skill.
//
// Distinct 5th helix core vs helix-smash(auto fireball smash-through) / prism-helix(color-match) /
// magma-dive(rising-lava race) / vortex-drop(autonomous-ring lead): here the skill is CENTERING each
// drop for PERFECT/FLOW, a precision-timing "flow state" loop, not side-picking or smashing.
//
// Built 100% from code so it renders reliably in WebGL with engine-code stripping disabled:
//   * NO Rigidbody / colliders. The ball is pure Transform-driven (custom gravity/bounce
//     integration) and every hit-test is a discrete slot lookup at the ring it reaches; PERFECT is a
//     sub-slot angular-error test against the gap centre.
//   * Rings are procedural annular-sector meshes (ArcMesh) parented under one rotating tower.
//   * Particles/feedback go through Juice (CreatePrimitive-based, strip-safe). Coexists with
//     Juice (sfx/bgm) and AutoShot.
public class PlumbDrop : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__PlumbDrop");
        go.AddComponent<PlumbDrop>();
        DontDestroyOnLoad(go);
    }

    // ---- geometry constants ----
    const int   NSEG = 12;                 // slots per ring (30° each)
    const float SLOT = 360f / NSEG;
    const float INNER = 0.62f, OUTER = 2.6f, THICK = 0.34f;
    const float LEVEL_GAP = 2.35f;         // vertical spacing between rings
    const float BALL_R = 0.42f;            // ball radius
    const float BALL_Z = -2.05f;           // ball sits on the front (camera side) of the rings
    const float BALL_ANG = 270f;           // world angle the ball drops through (front / camera side)
    const float HORIZON = 30f;             // generate rings this far below the ball
    const float CULL_ABOVE = 6f;           // remove rings this far above the ball
    const float BOUNCE_V = 7.4f;           // bounce launch speed
    const float GRAV = 22f;                // gravity
    const float TERMINAL = -19f;           // max fall speed (keeps drops readable)
    const float REQ_HALFW = 3.25f;         // keep the whole tower visible horizontally
    const float PERFECT_WIN = 12.5f;       // ± degrees off gap-centre that still scores PERFECT
    const int   FLOW_REQ = 4;              // consecutive PERFECTs to enter FLOW STATE

    enum Cell { Gap, Normal, Danger }

    class Ring
    {
        public int depth;                  // 0 = top, increases downward
        public float y;                    // local Y of this ring's mid-plane
        public Cell[] cell = new Cell[NSEG];
        public Transform root;             // parent of this ring's slot meshes (child of tower)
        public readonly List<Mesh> meshes = new List<Mesh>();  // owned procedural meshes (freed on removal)
        public bool alive = true;
        public int gapCenterSlot;          // for autopilot + PERFECT centre
        public float gapCenterLocal;       // local angle of the gap centre (for PERFECT test)
        public Transform pip;              // the gold centre-pip marker
        public float TopY => y + THICK * 0.5f;
    }

    // ---- scene refs ----
    Transform tower;       // rotates around Y; parents pillar + every ring
    Transform pillar, guide;
    Transform ball, ballVisual;
    Transform cam; Camera camComp;
    TextMesh hudScore, hudDepth, comboText, banner, dbg;
    Transform flowBarBg, flowBarFill;

    readonly List<Ring> rings = new List<Ring>();
    int targetIdx;         // index in `rings` of the ring the ball is currently testing against
    int genIndex;          // next ring depth to generate
    float genY;            // local Y of the last generated ring

    // ---- run state ----
    enum State { Playing, Over }
    State state = State.Playing;
    float towerAngle, angVel;              // tower rotation + keyboard inertia
    float ballY, velY;                     // ball vertical position/velocity
    int score, best, depth, bestDepth;
    int perfectStreak;                     // consecutive PERFECT drops (drives FLOW)
    int perfectsTotal;
    bool flowState;                        // in FLOW STATE (2x)
    float flowGlow;                        // 0..1 warm tint / trail intensity
    float squash;                          // ball squash on bounce
    float comboFlash, bannerTimer, trailTimer, pulse;
    int milestone;                         // last LEVEL milestone reached
    bool attract = true;

    // HUD layout adapts to aspect (Unity vertical FOV is fixed => portrait is much narrower)
    float hudScale = 1f, halfH = 3f, halfW = 4.6f;
    const float HUD_Z = 6.5f, FOV = 52f;
    float camDist = 8.5f;

    // pointer-drag steering
    bool ptrActive; float lastPtrX;

    // debug
    bool showDbg;

    // palette — cool teal/indigo tower, gold accents (distinct from helix-smash rainbow)
    static readonly Color[] PAL = {
        new Color(0.17f,0.55f,0.78f), new Color(0.20f,0.68f,0.72f),
        new Color(0.26f,0.46f,0.82f), new Color(0.34f,0.62f,0.86f),
        new Color(0.22f,0.60f,0.70f), new Color(0.30f,0.50f,0.80f),
    };
    static readonly Color GOLD = new Color(1f, 0.82f, 0.28f);
    Material dangerMat, dangerEdgeMat, ballMat, pillarMat, pipMat, guideMat;

    // ===================================================================== boot
    void Start()
    {
        // strip the default scene camera/light so we don't double-light or shoot the wrong camera
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);

        best = PlayerPrefs.GetInt("plumb_best", 0);
        bestDepth = PlayerPrefs.GetInt("plumb_bestdepth", 0);

        BuildEnvironment();
        BuildTower();
        BuildBall();
        BuildCamera();
        BuildHud();

        ballY = 1.8f;                // start above ring 0 (at y=0) so the first drop is a bounce
        genIndex = 0; genY = 0f; targetIdx = 0;
        while (genY > ballY - HORIZON) GenerateRing();
        UpdateCamera(0f, true);
        RefreshHud();
    }

    // ===================================================================== materials / mesh
    static Material Mat(Color c, float metallic = 0f, float smooth = 0.35f, bool emissive = false, float emi = 0.55f, bool noCull = false)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (noCull && m.HasProperty("_Cull")) m.SetFloat("_Cull", 0f);   // double-sided => winding-proof
        if (emissive && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    // cache normal-slot materials (palette index + shade) so each ring doesn't allocate fresh ones
    readonly Dictionary<int, Material> normalMatCache = new Dictionary<int, Material>();
    Material NormalMat(int palIdx, bool dark)
    {
        int key = palIdx * 2 + (dark ? 1 : 0);
        if (!normalMatCache.TryGetValue(key, out var m))
        {
            Color baseCol = PAL[palIdx] * (dark ? 0.80f : 1f);
            m = Mat(baseCol, 0.05f, 0.45f, true, 0.16f, true);
            normalMatCache[key] = m;
        }
        return m;
    }

    // Annular-sector slab built around the Y axis: radius [INNER,OUTER], extruded ±THICK/2,
    // spanning [startDeg, startDeg+sweepDeg]. Vertices live around the axis so a slot mesh just
    // needs localPosition Y; rotating the parent tower spins it correctly.
    static Mesh ArcMesh(float startDeg, float sweepDeg)
    {
        int seg = Mathf.Max(2, Mathf.RoundToInt(sweepDeg / 7f));
        float a0 = startDeg * Mathf.Deg2Rad, da = sweepDeg * Mathf.Deg2Rad / seg;
        float hy = THICK * 0.5f;
        var v = new List<Vector3>(); var tri = new List<int>();
        for (int i = 0; i <= seg; i++)
        {
            float a = a0 + da * i; float cx = Mathf.Cos(a), cz = Mathf.Sin(a);
            v.Add(new Vector3(cx * OUTER, hy, cz * OUTER));
            v.Add(new Vector3(cx * INNER, hy, cz * INNER));
            v.Add(new Vector3(cx * OUTER, -hy, cz * OUTER));
            v.Add(new Vector3(cx * INNER, -hy, cz * INNER));
        }
        for (int i = 0; i < seg; i++)
        {
            int b = i * 4, n = b + 4;
            tri.Add(b + 0); tri.Add(b + 1); tri.Add(n + 1); tri.Add(b + 0); tri.Add(n + 1); tri.Add(n + 0);
            tri.Add(b + 2); tri.Add(n + 2); tri.Add(n + 3); tri.Add(b + 2); tri.Add(n + 3); tri.Add(b + 3);
            tri.Add(b + 0); tri.Add(n + 0); tri.Add(n + 2); tri.Add(b + 0); tri.Add(n + 2); tri.Add(b + 2);
            tri.Add(b + 1); tri.Add(b + 3); tri.Add(n + 3); tri.Add(b + 1); tri.Add(n + 3); tri.Add(n + 1);
        }
        AddCap(tri, 0, true);
        AddCap(tri, seg * 4, false);
        var m = new Mesh();
        m.SetVertices(v); m.SetTriangles(tri, 0);
        m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }
    static void AddCap(List<int> tri, int b, bool front)
    {
        if (front) { tri.Add(b + 0); tri.Add(b + 2); tri.Add(b + 3); tri.Add(b + 0); tri.Add(b + 3); tri.Add(b + 1); }
        else       { tri.Add(b + 0); tri.Add(b + 3); tri.Add(b + 2); tri.Add(b + 0); tri.Add(b + 1); tri.Add(b + 3); }
    }

    GameObject SlotObj(Mesh m, Transform parent, Material mat)
    {
        var g = new GameObject("slot");
        g.transform.SetParent(parent, false);
        g.AddComponent<MeshFilter>().sharedMesh = m;
        g.AddComponent<MeshRenderer>().sharedMaterial = mat;
        return g;
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        var sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(1f, 0.97f, 0.92f);
        sun.intensity = 1.28f;
        sun.transform.rotation = Quaternion.Euler(48f, -28f, 0f);
        sun.shadows = LightShadows.Soft;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.34f, 0.44f, 0.62f);
        RenderSettings.ambientEquatorColor = new Color(0.24f, 0.30f, 0.44f);
        RenderSettings.ambientGroundColor  = new Color(0.08f, 0.10f, 0.16f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.06f, 0.09f, 0.16f);
        RenderSettings.fogStartDistance = 14f;
        RenderSettings.fogEndDistance = 34f;

        dangerMat     = Mat(new Color(0.09f, 0.10f, 0.15f), 0.1f, 0.25f, false, 0.55f, true);
        dangerEdgeMat = Mat(new Color(1f, 0.20f, 0.26f), 0f, 0.5f, true, 0.95f, true);
        ballMat       = Mat(new Color(0.92f, 0.97f, 1f), 0.1f, 0.7f, true, 0.5f);
        pillarMat     = Mat(new Color(0.16f, 0.19f, 0.28f), 0.2f, 0.4f);
        pipMat        = Mat(GOLD, 0.2f, 0.8f, true, 1.5f);
        guideMat      = Mat(new Color(0.75f, 0.9f, 1f), 0f, 0.5f, true, 0.7f, true);
    }

    void BuildTower()
    {
        tower = new GameObject("Tower").transform;
        var p = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        var col = p.GetComponent<Collider>(); if (col) Destroy(col);
        p.transform.SetParent(tower, false);
        p.transform.localScale = new Vector3(INNER * 1.7f, 60f, INNER * 1.7f);
        p.GetComponent<Renderer>().sharedMaterial = pillarMat;
        pillar = p.transform;

        // plumb-line guide: a thin bright vertical beam at the ball's front angle, showing the drop
        // line the player aligns each gap's centre-pip to. Not parented to the tower (world-fixed).
        var g = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        var gc = g.GetComponent<Collider>(); if (gc) Destroy(gc);
        g.transform.localScale = new Vector3(0.035f, 3.2f, 0.035f);
        g.GetComponent<Renderer>().sharedMaterial = guideMat;
        guide = g.transform;
    }

    void BuildBall()
    {
        ball = new GameObject("Ball").transform;
        ballVisual = new GameObject("BallVisual").transform;
        ballVisual.SetParent(ball, false);
        var s = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        var col = s.GetComponent<Collider>(); if (col) Destroy(col);
        s.transform.SetParent(ballVisual, false);
        s.transform.localScale = Vector3.one * (BALL_R * 2f);
        s.GetComponent<Renderer>().sharedMaterial = ballMat;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.05f, 0.07f, 0.13f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 80f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor;
        t.alignment = TextAlignment.Center;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    Transform MakeBar(Color c, float emi)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        var col = q.GetComponent<Collider>(); if (col) Destroy(col);
        q.GetComponent<Renderer>().sharedMaterial = Mat(c, 0f, 0.3f, true, emi, true);
        q.transform.SetParent(cam, false);
        q.transform.localRotation = Quaternion.identity;
        return q.transform;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.085f, Color.white, TextAnchor.UpperLeft);
        hudDepth = MakeText(0.060f, new Color(0.82f, 0.92f, 1f), TextAnchor.UpperRight);
        comboText = MakeText(0.12f, GOLD, TextAnchor.MiddleCenter);
        banner = MakeText(0.15f, Color.white, TextAnchor.MiddleCenter);
        dbg = MakeText(0.040f, new Color(0.6f, 1f, 0.7f), TextAnchor.LowerLeft);
        dbg.gameObject.SetActive(false);
        flowBarBg = MakeBar(new Color(0.15f, 0.18f, 0.26f), 0.2f);
        flowBarFill = MakeBar(GOLD, 1.2f);
        comboText.text = ""; banner.text = "";
        AdjustHud(); RefreshHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.3f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF = 6.0f;
        hudScale = Mathf.Clamp(halfW / REF, 0.16f, 1.3f);
        float ix = halfW * 0.95f, iy = halfH * 0.93f;
        hudScore.transform.localPosition = new Vector3(-ix, iy, HUD_Z); hudScore.characterSize = 0.085f * hudScale;
        hudDepth.transform.localPosition = new Vector3( ix, iy, HUD_Z); hudDepth.characterSize = 0.060f * hudScale;
        dbg.transform.localPosition      = new Vector3(-ix, -iy * 0.55f, HUD_Z); dbg.characterSize = 0.040f * hudScale;
        comboText.transform.localPosition = new Vector3(0, halfH * 0.46f, HUD_Z);
        if (comboFlash <= 0f) comboText.characterSize = 0.12f * hudScale;

        // FLOW meter: a slim centred bar below the score row, clear of the edge-anchored HUD text
        float barW = halfW * 0.7f, barH = 0.045f * halfH, by = halfH * 0.66f;
        flowBarBg.localScale = new Vector3(barW, barH, 1f);
        flowBarBg.localPosition = new Vector3(0, by, HUD_Z + 0.02f);
        UpdateFlowBar();
    }

    void UpdateFlowBar()
    {
        if (flowBarBg == null) return;
        float frac = flowState ? 1f : Mathf.Clamp01((float)perfectStreak / FLOW_REQ);
        float barW = flowBarBg.localScale.x, barH = flowBarBg.localScale.y;
        flowBarFill.localScale = new Vector3(Mathf.Max(0.0001f, barW * frac), barH * 0.7f, 1f);
        flowBarFill.localPosition = new Vector3(-barW * 0.5f + barW * frac * 0.5f, flowBarBg.localPosition.y, HUD_Z + 0.01f);
        Color fc = flowState ? new Color(1f, 0.5f, 0.15f) : GOLD;
        var r = flowBarFill.GetComponent<Renderer>();
        if (r && r.sharedMaterial.HasProperty("_BaseColor")) r.sharedMaterial.SetColor("_BaseColor", fc);
        if (r && r.sharedMaterial.HasProperty("_EmissionColor")) r.sharedMaterial.SetColor("_EmissionColor", fc * (flowState ? 1.6f : 1.2f));
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score;
        if (hudDepth) hudDepth.text = "DEPTH  " + depth + "\nBEST  " + best;
    }

    // ===================================================================== generation
    void GenerateRing()
    {
        int d = genIndex;
        var r = new Ring { depth = d, y = genY };
        r.root = new GameObject("ring" + d).transform;
        r.root.SetParent(tower, false);
        r.root.localPosition = new Vector3(0, r.y, 0);

        // difficulty: gap narrows, danger arcs appear deeper (PERFECT window stays fixed)
        int gapLen = Mathf.Clamp(4 - d / 16, 2, 4);          // slots forming the gap (60°..120°)
        int dangerCount = Mathf.Clamp((d - 4) / 6, 0, 5);
        int gapStart = Random.Range(0, NSEG);
        for (int i = 0; i < NSEG; i++) r.cell[i] = Cell.Normal;
        for (int i = 0; i < gapLen; i++) r.cell[(gapStart + i) % NSEG] = Cell.Gap;
        r.gapCenterSlot = (gapStart + gapLen / 2) % NSEG;
        r.gapCenterLocal = (gapStart + gapLen * 0.5f) * SLOT;   // continuous centre (handles even lengths)

        var solid = new List<int>();
        for (int i = 0; i < NSEG; i++) if (r.cell[i] == Cell.Normal) solid.Add(i);
        for (int k = 0; k < dangerCount && solid.Count > 1; k++)
        {
            int pick = Random.Range(0, solid.Count);
            r.cell[solid[pick]] = Cell.Danger; solid.RemoveAt(pick);
        }

        int s = 0;
        while (s < NSEG)
        {
            if (r.cell[s] == Cell.Gap) { s++; continue; }
            Cell kind = r.cell[s];
            int run = 1;
            while (s + run < NSEG && r.cell[s + run] == kind) run++;
            float start = s * SLOT + 1.2f;
            float sweep = run * SLOT - 2.4f;
            var mesh = ArcMesh(start, sweep); r.meshes.Add(mesh);
            if (kind == Cell.Danger)
            {
                SlotObj(mesh, r.root, dangerMat);
                var edge = ArcMesh(start, sweep); r.meshes.Add(edge);
                SlotObj(edge, r.root, dangerEdgeMat).transform.localScale = new Vector3(1f, 1.06f, 1f);
            }
            else
            {
                SlotObj(mesh, r.root, NormalMat(d % PAL.Length, (s % 2) != 0));
            }
            s += run;
        }

        // gold CENTRE-PIP floating in the gap opening — the PERFECT target. A small glowing octahedron.
        var pip = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        var pc = pip.GetComponent<Collider>(); if (pc) Destroy(pc);
        pip.transform.SetParent(r.root, false);
        float ca = r.gapCenterLocal * Mathf.Deg2Rad;
        float pr = (INNER + OUTER) * 0.5f;
        pip.transform.localPosition = new Vector3(Mathf.Cos(ca) * pr, 0f, Mathf.Sin(ca) * pr);
        pip.transform.localScale = new Vector3(0.28f, 0.44f, 0.28f);
        pip.GetComponent<Renderer>().sharedMaterial = pipMat;
        r.pip = pip.transform;

        rings.Add(r);
        genIndex++; genY -= LEVEL_GAP;
    }

    void DestroyRing(Ring r)
    {
        if (r == null) return;
        if (r.root) Destroy(r.root.gameObject);
        for (int i = 0; i < r.meshes.Count; i++) if (r.meshes[i]) Destroy(r.meshes[i]);
        r.meshes.Clear();
    }

    void CullAbove()
    {
        float cutoff = ballY + CULL_ABOVE;
        while (rings.Count > 0 && rings[0].y > cutoff && targetIdx > 0)
        {
            DestroyRing(rings[0]);
            rings.RemoveAt(0); targetIdx--;
        }
    }

    int SlotUnderBall()
    {
        float local = Mathf.Repeat(BALL_ANG - towerAngle, 360f);
        return Mathf.FloorToInt(local / SLOT) % NSEG;
    }

    // signed angular error (deg) between the ball's drop angle and a ring's gap centre.
    float GapCenterError(Ring r)
    {
        float ballLocal = Mathf.Repeat(BALL_ANG - towerAngle, 360f);
        return Mathf.DeltaAngle(ballLocal, r.gapCenterLocal);
    }

    // ===================================================================== input
    void GatherInput()
    {
        float key = Input.GetAxisRaw("Horizontal");
        float targetAng = key * (flowState ? 275f : 230f);
        angVel = Mathf.MoveTowards(angVel, targetAng, 1400f * Time.deltaTime);
        float delta = angVel * Time.deltaTime;

        bool down = Input.GetMouseButton(0) || Input.touchCount > 0;
        float px = Input.touchCount > 0 ? Input.GetTouch(0).position.x : Input.mousePosition.x;
        if (down)
        {
            if (!ptrActive) { ptrActive = true; lastPtrX = px; }
            float dx = px - lastPtrX; lastPtrX = px;
            delta += (dx / Mathf.Max(1f, Screen.width)) * 360f * 0.9f;
        }
        else ptrActive = false;

        if (Mathf.Abs(key) > 0.01f || (Mathf.Abs(delta) > 0.001f && down) || Input.anyKeyDown) attract = false;

        if (attract) delta = AttractDelta();
        towerAngle = Mathf.Repeat(towerAngle + delta, 360f);
        tower.localRotation = Quaternion.Euler(0, towerAngle, 0);
    }

    // gently auto-aligns the next ring's gap CENTRE under the ball (dead-centre => PERFECT drops in
    // the demo, so the attract loop shows FLOW STATE). Parks on a solid slot after a while so the
    // idle in-engine demo bounces in place instead of descending forever.
    const int ATTRACT_MAX = 16;
    float AttractDelta()
    {
        if (targetIdx >= rings.Count) return 60f * Time.deltaTime;
        var r = rings[targetIdx];
        float wantLocal;
        if (depth >= ATTRACT_MAX)
        {
            int slot = -1;
            for (int i = 0; i < NSEG; i++) if (r.cell[i] == Cell.Normal) { slot = i; break; }
            wantLocal = (slot < 0 ? r.gapCenterLocal : (slot + 0.5f) * SLOT);
        }
        else wantLocal = r.gapCenterLocal;
        float wantTower = Mathf.Repeat(BALL_ANG - wantLocal, 360f);
        float diff = Mathf.DeltaAngle(towerAngle, wantTower);
        // snap tightly to the gap CENTRE so the idle demo lands PERFECTs and shows FLOW STATE
        return Mathf.Clamp(diff, -180f, 180f) * Mathf.Min(1f, 18f * Time.deltaTime);
    }

    // ===================================================================== main loop
    void Update()
    {
        float dt = Time.deltaTime;
        if (dt > 0.05f) dt = 0.05f;

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        if (state == State.Over)
        {
            if (Input.anyKeyDown || Input.GetMouseButtonDown(0) || (Input.touchCount > 0 && Input.GetTouch(0).phase == TouchPhase.Began))
            { attract = false; Restart(); }
            UpdateBallVisual(dt);
            UpdateCamera(dt, false);
            TickHud(dt);
            return;
        }

        GatherInput();

        velY -= GRAV * dt;
        if (velY < TERMINAL) velY = TERMINAL;
        ballY += velY * dt;

        if (velY <= 0f) ResolveDescent();

        ball.position = new Vector3(0, ballY, BALL_Z);

        Generate();
        CullAbove();
        SpinPips(dt);
        UpdateBallVisual(dt);
        UpdateCamera(dt, false);
        TickHud(dt);
        if (showDbg) UpdateDbg();
    }

    void Generate()
    {
        while (genY > ballY - HORIZON) GenerateRing();
    }

    void ResolveDescent()
    {
        float ballBottom = ballY - BALL_R;
        int guard = 0;
        while (targetIdx < rings.Count && guard++ < 40)
        {
            var r = rings[targetIdx];
            if (r == null || !r.alive) { targetIdx++; continue; }
            if (ballBottom > r.TopY) break;            // not reached this ring yet
            int slot = SlotUnderBall();
            Cell c = r.cell[slot];

            if (c == Cell.Gap)    { PassGap(r); targetIdx++; continue; }
            if (c == Cell.Danger) { Die(r); return; }
            Bounce(r); return;                          // solid -> bounce, stop here
        }
    }

    // ===================================================================== events
    void PassGap(Ring r)
    {
        depth++;
        float err = Mathf.Abs(GapCenterError(r));
        bool perfect = err <= PERFECT_WIN;

        if (perfect)
        {
            perfectStreak++; perfectsTotal++;
            if (!flowState && perfectStreak >= FLOW_REQ) EnterFlow();
            int mult = flowState ? 2 : 1;
            int gain = (15 + perfectStreak * 5) * mult;
            score += gain;
            pulse = 1f;
            // rising pentatonic chime — climbs with the streak, so a clean run plays a melody
            int[] penta = { 0, 2, 4, 7, 9, 12, 14, 16 };
            int step = penta[Mathf.Min(perfectStreak, penta.Length - 1)];
            Juice.Blip(523f * Mathf.Pow(1.05946f, step), 0.07f, 0.42f);
            Juice.Pop(new Vector3(0, r.y, BALL_Z), GOLD, 8);
            if (r.pip) Juice.Pop(r.pip.position, new Color(1f, 0.95f, 0.6f), 5);
            comboText.text = "PERFECT x" + perfectStreak; comboFlash = 1f; FlashCombo();
        }
        else
        {
            // clean pass but off-centre — safe, small score, streak resets
            score += 6;
            if (perfectStreak > 0 || flowState) BreakFlow();
            Juice.Blip(300f, 0.05f, 0.28f);
            Juice.Pop(new Vector3(0, r.y, BALL_Z), new Color(0.6f, 0.8f, 1f), 4);
            comboText.text = "";
        }
        Milestones();
        RefreshHud();
        UpdateFlowBar();
    }

    void EnterFlow()
    {
        flowState = true;
        Juice.Blip(392f, 0.16f, 0.5f); Juice.Blip(523f, 0.16f, 0.45f); Juice.Blip(659f, 0.18f, 0.4f);
        Juice.Shake(0.2f);
        FloatText("FLOW STATE  x2", new Color(1f, 0.62f, 0.2f));
    }

    void BreakFlow()
    {
        if (flowState) { FloatText("FLOW LOST", new Color(0.7f, 0.8f, 1f)); Juice.Blip(200f, 0.14f, 0.4f); }
        flowState = false;
        perfectStreak = 0;
        comboFlash = 0f;
    }

    void Bounce(Ring r)
    {
        // Resting/bouncing on a platform is the NORMAL between-drops rhythm of a helix — it is NOT
        // a failure and must NOT reset the PERFECT streak (a bounce happens every level, so resetting
        // here would make FLOW unreachable). Only an off-centre (OK) pass breaks the streak.
        velY = BOUNCE_V;
        squash = 1f;
        Juice.Blip(330f + Random.Range(-25f, 45f), 0.06f, 0.26f);   // plop, varied pitch
        Juice.Pop(new Vector3(0, r.TopY, BALL_Z), PAL[r.depth % PAL.Length] * 1.1f, 4);
    }

    void Die(Ring r)
    {
        state = State.Over;
        velY = 0f;
        flowState = false;
        Juice.Lose(); Juice.Shake(0.55f);
        Juice.Pop(ball.position, new Color(1f, 0.25f, 0.2f), 18);
        bool nb = score > best, nd = depth > bestDepth;
        if (nb) { best = score; PlayerPrefs.SetInt("plumb_best", best); }
        if (nd) { bestDepth = depth; PlayerPrefs.SetInt("plumb_bestdepth", bestDepth); }
        PlayerPrefs.Save();
        comboText.text = "";
        SetLiveHud(false);                             // hide live SCORE/DEPTH/meter so the banner is clean
        banner.transform.localPosition = new Vector3(0, 0, HUD_Z);
        banner.characterSize = 0.088f * hudScale;
        banner.color = Color.white;
        banner.text = "WIPEOUT\n\nSCORE  " + score + "\nDEPTH  " + depth + "  PERFECTS  " + perfectsTotal
                    + (nb ? "\nNEW BEST!" : "\nBEST  " + best) + "\n\nTAP TO DROP AGAIN";
        bannerTimer = 9999f;
        RefreshHud();
        UpdateFlowBar();
    }

    void Milestones()
    {
        int m = depth / 10;
        if (m > milestone)
        {
            milestone = m;
            score += 100;
            FloatText("LEVEL " + (m + 1), new Color(0.5f, 1f, 0.7f));
            Juice.Score(ball.position + Vector3.up * 0.5f);
        }
    }

    void Restart()
    {
        foreach (var r in rings) DestroyRing(r);
        rings.Clear();
        state = State.Playing;
        towerAngle = 0; angVel = 0; tower.localRotation = Quaternion.identity;
        ballY = 1.8f; velY = 0f; squash = 0f;
        score = 0; depth = 0; perfectStreak = 0; perfectsTotal = 0; milestone = 0;
        flowState = false; flowGlow = 0f;
        genIndex = 0; genY = 0f; targetIdx = 0;
        banner.text = ""; banner.color = Color.white; comboText.text = "";
        SetLiveHud(true);
        while (genY > ballY - HORIZON) GenerateRing();
        UpdateCamera(0f, true);
        RefreshHud();
        UpdateFlowBar();
    }

    void SetLiveHud(bool on)
    {
        if (hudScore) hudScore.gameObject.SetActive(on);
        if (hudDepth) hudDepth.gameObject.SetActive(on);
        if (flowBarBg) flowBarBg.gameObject.SetActive(on);
        if (flowBarFill) flowBarFill.gameObject.SetActive(on);
    }

    // ===================================================================== visual / camera
    void FlashCombo()
    {
        comboText.color = flowState ? new Color(1f, 0.5f, 0.18f)
                        : perfectStreak >= 3 ? new Color(1f, 0.72f, 0.25f)
                                             : GOLD;
    }

    void FloatText(string s, Color c)
    {
        banner.transform.localPosition = new Vector3(0, -halfH * 0.4f, HUD_Z);
        banner.characterSize = 0.14f * hudScale;
        banner.text = s; banner.color = c; bannerTimer = 0.75f;
    }

    void SpinPips(float dt)
    {
        // rotate + bob the centre pips so they read as collectible targets
        float t = Time.time;
        for (int i = 0; i < rings.Count; i++)
        {
            var p = rings[i].pip;
            if (p == null) continue;
            p.localRotation = Quaternion.Euler(0, t * 140f, 0);
        }
    }

    void UpdateBallVisual(float dt)
    {
        squash = Mathf.MoveTowards(squash, 0f, dt * 4.5f);
        float fall = Mathf.Clamp01(-velY / 12f);
        float sy = (1f - squash * 0.45f) * (1f + fall * 0.25f);
        float sxz = (1f + squash * 0.35f) * (1f - fall * 0.12f);
        ballVisual.localScale = new Vector3(sxz, sy, sxz);

        flowGlow = Mathf.MoveTowards(flowGlow, flowState ? 1f : 0f, dt * 3.5f);
        var baseCol = Color.Lerp(new Color(0.92f, 0.97f, 1f), new Color(1f, 0.62f, 0.16f), flowGlow);
        if (ballMat.HasProperty("_BaseColor")) ballMat.SetColor("_BaseColor", baseCol);
        if (ballMat.HasProperty("_Color")) ballMat.SetColor("_Color", baseCol);
        if (ballMat.HasProperty("_EmissionColor")) ballMat.SetColor("_EmissionColor", baseCol * (0.5f + flowGlow * 0.9f));

        // FLOW trail: drop fading gold pops behind a fast-falling glowing ball
        if (flowState && velY < -3f)
        {
            trailTimer -= dt;
            if (trailTimer <= 0f)
            {
                trailTimer = 0.045f;
                Juice.Pop(ball.position, new Color(1f, 0.6f, 0.15f), 1);
            }
        }
    }

    void UpdateCamera(float dt, bool snap)
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.3f, camComp.aspect);
        float t = Mathf.Tan(FOV * 0.5f * Mathf.Deg2Rad);
        camDist = Mathf.Max(8.5f, REQ_HALFW / Mathf.Max(0.05f, aspect * t));
        // small pulse/kick on a PERFECT for punch
        pulse = Mathf.MoveTowards(pulse, 0f, dt * 3.2f);
        Vector3 want = new Vector3(0, ballY + 3.6f, -camDist + pulse * 0.4f);
        Vector3 look = new Vector3(0, ballY - 1.6f, 0);
        if (snap) cam.position = want;
        else cam.position = Vector3.Lerp(cam.position, want, 1f - Mathf.Exp(-9f * dt));
        cam.rotation = Quaternion.LookRotation(look - cam.position, Vector3.up);
        camComp.fieldOfView = FOV + pulse * 2.5f;
        if (pillar) pillar.position = new Vector3(0, ballY - 6f, 0);
        if (guide)
        {
            // plumb line sits at the ball's front angle, a little below the ball, world-fixed
            float pr = (INNER + OUTER) * 0.5f;
            float a = BALL_ANG * Mathf.Deg2Rad;
            guide.position = new Vector3(Mathf.Cos(a) * pr, ballY - 2.6f, Mathf.Sin(a) * pr);
        }
        AdjustHud();
    }

    void TickHud(float dt)
    {
        if (comboFlash > 0f)
        {
            comboFlash -= dt * 2.2f;
            comboText.characterSize = 0.12f * hudScale * (1f + Mathf.Max(0f, comboFlash) * 0.6f);
        }
        if (bannerTimer > 0f && bannerTimer < 9000f)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) { banner.text = ""; banner.color = Color.white; }
        }
    }

    void UpdateDbg()
    {
        var r = (targetIdx < rings.Count) ? rings[targetIdx] : null;
        float err = r != null ? GapCenterError(r) : 0f;
        dbg.text = string.Format(
            "state {0}  flow {1} glow {2:0.0}\nballY {3:0.0} velY {4:0.0} sq {5:0.0}\nang {6:0} slot {7} tIdx {8} err {9:0.0}\nscore {10} depth {11} pStreak {12} pTot {13}\nrings {14}  fps {15:0}\nasp {16:0.00} camD {17:0.0} hW {18:0.0}",
            state, flowState, flowGlow, ballY, velY, squash, towerAngle, SlotUnderBall(), targetIdx, err,
            score, depth, perfectStreak, perfectsTotal, rings.Count,
            1f / Mathf.Max(0.0001f, Time.smoothDeltaTime), camComp.aspect, camDist, halfW);
    }
}
