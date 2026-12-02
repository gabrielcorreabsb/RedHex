# ROADMAP — RedHex (RX 9070 XT 16 GB RDNA 4 + 9800X3D + 32 GB RAM)

Roadmap unificado do RedHex, fork de `eikkapine/jaxe`, para **Windows 10/11 x64 · AMD Radeon RX 9070 XT 16 GB (RDNA 4 / GFX12, ReBAR) · Ryzen 7 9800X3D · 32 GB RAM · RT off primário** (perfis Series X & Series S), mantendo sincronização limpa com o upstream.

> Referência técnica de SDKs, specs `.refs/`, ferramentas CLI (`dxc`, `PresentMon`, `rga`, `rgd`, `pixtool`) e arquitetura D3D12/RDNA 4: [docs/guides/rdna4-optimization-guide.md](docs/guides/rdna4-optimization-guide.md).  
> Catálogo de repositórios externos para auditoria clean-room (BCPack GPU, D3D12.X, RHI): [docs/ops/reference-repositories.md](docs/ops/reference-repositories.md).

---

## Baseline Atual (`dev`)

- **Upstream sincronizado:** `main` em `2dc89da` (`v2026.11.30.5`) e integrado em `dev` (`6da96d66`), mantendo todas as otimizações locais + `REDHEX_PIPELINE_WAIT_MS=16` / `warm --used` no launcher (`dff7bbf8`).
- **Cache de shaders preservado:** `TRANSLATOR_VERSION = 7` em `dev` desde o merge do Lote de Shaders v7 (`0781f2ef`); a primeira execução descarta o cache v6 (shaders + pipelines). SM 6.7/6.8 ficam para o Lote v8 (Wave 2).
- **Ferramental local:** `.refs/` (`DirectX-Specs`, `GDK`, `windows-rs`, `agility-sdk` 1.722.1-preview, `directstorage-sdk` 1.4.0, `winpix` 1.0.240308001, `dxc` v1.9.2609, `PresentMon` v2.6.0) pronto via [scripts/setup-refs.ps1](scripts/setup-refs.ps1).

---

## Fila Imediata de Execução — Ports Clean-Room (`foxhound` & `Darner`)

Para não misturar variáveis nos números de **Native FPS (FG OFF)** e `p99`, os PRs 1–3 preservam `TRANSLATOR_VERSION = 6` e entram em PRs isolados (worktrees dedicadas a partir de `dev`). Mudanças em `crates/redhex-shader` vão exclusivamente para o Lote de Shaders v7.

### PR 1 — Quick Wins (CPU + Estabilidade Visual, baixo risco) *(integrado em `dev`)*
- [x] **`foxhound` `e659ba8c` (`OnceLock`):** já presente em `crates/redhex-gpu/src/shadow.rs` (`wide_threads()` guarda `REDHEX_WIDE_THREADS` / `available_parallelism()` num `OnceLock`); nada a portar.
- [x] **`foxhound` `dd8c48ab` (PR #80, `guard_ahead`):** guards de write-watch da view memory agrupados em um único lock por submissão (`crate::watch::guard_ahead`, chamado em `host.rs` sobre `guarded_refreshes`); `REDHEX_GUARD_BATCH=0` desliga. Respeita os ports #6 (`guard_ahead_shared`) e #7 (`note_and_publish`).
- [x] **`Darner` `66124155` (apenas `heap_used`):** janelas de mesh lidas via heap marcadas como usadas a cada passagem (`crate::shadow::heap_used`, `REDHEX_HEAP_WINDOWS_USED=0` desliga), impedindo eviction precoce por `REDHEX_CARD_WINDOW_IDLE_MS`. A parte de espera global de pipeline foi descartada para preservar `REDHEX_PIPELINE_WAIT_MS=16`.
- [x] **`foxhound` `39e33eb0` (`unordered_now_kb`):** cópia host criada na escrita da view para texturas UAV pequenas (`crate::resource::made_with_its_view`, `REDHEX_UNORDERED_NOW_KB`, 1024 KiB por padrão; `0` desliga), corrigindo terreno preto próximo à água sem tocar em `redhex-shader`.

### PR 2 — GPU Batching (A/B isolado) *(integrado em `dev`)*
- [x] **`Darner` `330d1c27` / `foxhound` `03cd7475` (`card_batch`):** consolidar dispatches de `CARD_COMPARE` (`CARD_COMPARE_BATCH`, `REDHEX_CARD_BATCH=0` desliga) + bitset join (`shadow::card_piece_runs`) em um único batch por recurso/modo, reduzindo overhead de submissão na CPU e bolhas curtas na RX 9070 XT.

### PR 3 — Async Submit / Início da Track 2C (Opt-in isolado + Replay + Debug Layer)
- [x] *(merge `cbf5f482`, PR 3: opt-in `REDHEX_SUBMIT_SPLIT`, `REDHEX_OFF_LINE`, `REDHEX_ASK_FIRST`; replay 4/4; A/B pendente)* **`foxhound` `662ed959` + `1af17abf` (`56a32415`):** portar sobreposição de preparação/envio (`submit_split`, `ask_first`, `off_line`) atrás de switch opt-in (`REDHEX_...`), preparando submit `N+1` enquanto `N` executa. **Obrigatório** validar na suíte de replay (`crates/redhex-gpu/tests/replay.rs`) e com `REDHEX_D3D12_DEBUG=1` antes de comparar Native FPS (FG OFF) e `p99` contra a baseline da Track 4B.

### PR 4 — Lote de Shaders v7 (`feat/shader-rdna4`) *(integrado em `dev`, `0781f2ef`)*
Correção e enxugamento do tradutor (agnóstico de GPU, pré-requisito para a otimização RDNA 4). Ordem da branch: Wave 1 (1–5) → Wave 1b (7–14) → Wave 1c (15–16) → commit 6 (bump). Todo port com crédito (projeto, hash, autor) no commit e em [CREDITS.md](CREDITS.md); nenhum workaround wave32 de NVIDIA (`46e7ee98`, `cfb308ea`, `85b56b99`, `4ec928a6`, `1d82aac6`, `05d1c564`).
- **Wave 1 — Glitches, precisão e CFG:**
  - [x] 1. Loops de trip-count constante além do `loop_cap` (`Darner` `1d536280` + `04ad9975`, `PS_IntegrateEnvBRDF`).
  - [x] 2. `CS_RaytraceShadows*` ocluídos com builder RT desligado (`8e53c2c5`), adaptado a `REDHEX_BVH_BUILDER` + chaves de cache em `shader_cache.rs`.
  - [x] 3. Store inteiro empacotado de 4 canais + alinhamento dword (`033c372c` + `844200e9`).
  - [x] 4. Cobertura EXEC em endereços VALU + origem SGPR por `s_xor` (`4408399e` + `ac848749`).
  - [x] 5. CFG DXIL: coalesce de blocos de predecessor único e diamantes mortos (`f7624c66`), sob `REDHEX_SHADER_OPT`.
- **Wave 1b — Correções de lowering:**
  - [x] 7. `c3a744d8` (float→int sem arredondamento duplo) · 8. `d6339f75` (modificadores em `v_cmp_class_f32`) · 9. `a26b120b` (`s_add_u32` + `src_scc` em endereços altos) · 10. `bf23c097` (`evalCentroid` misto) · 11. `e2738fb1` (offset Z em texturas 3D) · 12. `a1c22505` (slice/face de cube-array) · 13. `7e587ff6` (`ds_permute_b32` / `ds_nop`).
  - [x] 14. `5baad7e3`: auto-clean do cache de outro tradutor na inicialização (necessário para o bump).
- **Wave 1c — Otimização de DXIL (sob `REDHEX_SHADER_OPT`, maior risco):**
  - [x] 15. `5aa3361e` (folding de selects guarded/bitcast/And-Or) · ~~16. `68970432`~~ pulado: o subsistema de marcas de textura amostrada que ele deduplica não existe nesta base.
- **Fechamento:**
  - [x] 6. `TRANSLATOR_VERSION` 6 → 7 + auditoria `.refs` da Wave 2 (PSV0 v2, SM do host, `WaveSize` range, `REDHEX_RDNA_FLOAT`).
  - [x] Verificação (342 testes `redhex-shader` com `REDHEX_DXIL`, +29 sobre o `dev`; `rga` GFX12 não rodado): `xtask` + `policy`, `redhex-shader --lib` completo com `REDHEX_DXIL` (contagem de testes > `dev`, 0 falhas), `shader_cache::`, `check --features diagnostics` e `--release` sem warnings; relatório `rga` GFX12 (VGPR/SGPR/ocupação) antes/depois dos commits 5, 15 e 16.
  - [x] **Smoke test aprovado (2026-11-30, RX 9070 XT, 720p→1080p FSR4 Quality, FG OFF):** warm `--used` 4.179 pipelines, 0 ruins; sombras sem pontos brancos, céu/IBL corretos, sem glitch novo. Baseline: **38 FPS nativo, 1% low 25, 26,5 ms**, CPU 95% / GPU 85% (**limitado pela CPU**), VRAM ~12,2 GB, commit ~43 GB (acima dos 32 GB físicos).
  - [x] **Smoke A/B mesmo trajeto (2026-11-30, RX 9070 XT, Series S 1080p, FG OFF, 60 s parado + 60 s a pé + 60 s de carro, primeiros 40 s descartados):** v7 32,9 FPS (avg 30,4 ms, p95 60,4, p99 105,7); `dev` 36,6 FPS (27,4 / 46,3 / 65,8); `dev` + `REDHEX_AMBIENT_TILED=1` 38,7 e 36,8 FPS em duas runs (variação entre runs ≈ ganho: **sem ganho medido**, sem defeito, segue opt-in); `REDHEX_PIPELINE_WAIT_MS=500` sem ganho e sem draw pulado no log (pipelines já aquecidas): manter 16. Logs sem erro; avisos idênticos ao v7. Um polígono esticado numa única run não se repetiu em três runs seguintes (esporádico, não atribuído à 6E).
  - [ ] **Streaming visual (antigo, presente desde o v7):** manchas pretas no asfalto e objetos que somem ao se aproximar (troca de LOD/textura ainda não residente; relacionar com os 200+ avisos `uploaded again` e com o A/B de `REDHEX_DSTORAGE_IO`); artefatos em árvores distantes, idem.

### Rede de Segurança & Ajuste Fino (pós-PR 1–3)
- [ ] **Baseline `REDHEX_PORT_CONSTANTS=0`:** testar desligado via `Extra=` no launcher (`release/RedHex.ps1`) em A/B contra `=1`, preparando baseline para o Constant Ring da Track 4C.
- [ ] **`Darner` `3fed39f8` (`texture_keep_free_mb`):** testar headroom mínimo de 512 MiB de VRAM livre via DXGI com `auto_texture_max` (`2048`) em sessões longas nos 16 GB da 9070 XT para evitar paging silencioso do WDDM.
- [ ] **Baixa prioridade:** `foxhound` `c3999960` (QoL: raw HID DualShock 4/DualSense + `keep_awake`); `Darner` `0c8c2092` (`send::trim`, só manter se o benchmark acusar realocação sob pressão); `foxhound` `a7738a4a` + `7e776fd6` (read-back do mapa de altura do oceano).

### Novas Referências 2026-12-02 (`foxhound` `next`, `sandbar`, `darner`) — mapeado, adiado
Auditado com `git show`; nada portado ainda. Cada lane a partir de `dev`, com crédito (projeto, hash, autor) no commit e em [CREDITS.md](CREDITS.md). Motivação no baseline: limite de CPU (95% CPU / 85% GPU) e commit ~43 GB acima dos 32 GB físicos.
- **Track 3A — coberto, não portar:** `foxhound` `e185dad7` (crash do compilador AMD com consulta de tamanho e load do mesmo raw buffer no mesmo bloco, RX 9070 XT/9070/9060 XT) já é evitado no `dev` pelo caminho `from_table` / `VIEW_SIZES` de `emit/lower.rs` (`dc3cdfb`, `96d07b9`). Portar a divisão de bloco só se o crash reaparecer (exigiria bump de `TRANSLATOR_VERSION`).
- **Track 1B — `feat/xmem-spare` (`xmem.rs`, não é hot file, pode rodar em paralelo):**
  - [ ] `foxhound` `b144af21` (8 GiB da janela do título reservados no início, devolvidos se uma reserva grande for recusada) + `4fe3c255` (512 MB abaixo de 4 GiB para reservas 32-bit). Conferir contra `LOW_HOLD` (192 MiB) / `LOW_GUARDS` antes de portar; A/B de commit e de falhas de reserva.
- **Track 1B/1C — `feat/texture-park-room` (`pool.rs`, `resource.rs`; hot file, serializar):**
  - [ ] `darner` `0537154e`: o texture park deixa a margem das cópias de buffers do título no card (lá: 6,7 → 14,8 fps). Adaptar ao `REDHEX_TEXTURE_ROOM_PERCENT` existente; relacionar com o item de streaming visual do PR 4.
  - [ ] `foxhound` `b890d7bf` (128 MB de scratch mantidos sob pressão) + `be6b7ac2` (scratch de indirect batches devolvido a um pool).
- **Track 2B — `feat/lock-contention` (`shadow.rs`, `descriptor/host.rs`; hot files, depois da lane acima):**
  - [ ] `sandbar` `d0132b24`: tabela de windows lida sob read lock, window nova criada fora dele; slots dinâmicos de descriptor pegos em blocos de 256 por thread (switch opt-in `REDHEX_...`).
  - [ ] `sandbar` `e4142045` (vertex streams limitados à próxima textura em uso, opt-in `REDHEX_...`); medições deles são de RTX 3080.
- **Track 1A — só A/B, sem código:**
  - [ ] `sandbar` `9de6e35f`: `REDHEX_WINDOW_KB=256` + `REDHEX_WINDOW_TAILS=1` na RX 9070 XT (lá: ~1 GB a menos de VRAM, +1,5–2 fps).
  - [ ] `foxhound` `476b54c5`: threads de lista seguindo a CPU (8 a partir de 16 lógicos).
- **Launcher (`feat/launcher-profiles`):** `foxhound` `4866a5ef` + `1f396a4c` (Recommended escolhe Series S abaixo de 20 GB de RAM).
- **Backlog:** `darner` `f08e807b` (root args já presentes na lista não reenviados), `darner` `82aa8623` (nitidez NIS, MIT, alternativa ao RCAS), `darner` `a7d321b1` (preload em janela própria).
- **Não portar:** BCPack study, perfil 3440x1440 e mudanças de launcher/DLSS só NVIDIA do `foxhound`; renomeação `DARNER_` / `jaxe-*`.

### Itens Explicitamente Descartados (Não Portar)
- `Darner` `ec3ac62b` (512 MB low reserve): `jaxe` já usa `LOW_HOLD` (`192 MiB`) + `LOW_GUARDS` em `crates/redhex-hle/src/modules/xmem.rs`.
- `Darner` `40e39dbf` / `e0f3e081`: usa `slots_showing`/`SLOT_LOOKING` inexistentes no `jaxe`.
- `Darner` `78978f86` (`#3838`): nunca ativado neste fork.
- `Darner` `cbb4fe61` (`native_wide`): `jaxe` já resolve resoluções/ultrawide via módulo ultrawide opcional.
- `Darner` `46e7ee98` (ordenação cross-half em wave64 dobrada): workaround de host wave32; RDNA executa wave64 nativo.
- `Darner` `698ab79e` (metadata `0x403`): fora do escopo de shaders; avaliar em lane do loader.
- `pipeline_wait_all` de `66124155`: conflita diretamente com `REDHEX_PIPELINE_WAIT_MS=16`.
- `redhex-rhi` Layer 2 (texture state tracker): não portar enquanto a regressão visual de flash branco no upstream não for resolvida.

---

## Fases do Projeto

### Phase 0 — Repo Organization, Sync & References *(Done)*
- [x] Espelho limpo `main` ↔ `upstream/main` (atualizado até `2dc89da` / `v2026.11.30.5`) e branch de integração `dev`.
- [x] Remotes read-only configurados (`upstream`, `darner`, `foxhound`, `sandbar`) em `scripts/sync-upstream.ps1` e `AGENTS.md`.
- [x] *(2026-12-02)* `upstream` apontado para `eikkapine/jaxe`, `darner` para `codeberg.org/TrustNo1-Coder/Darner`, e workspace renomeado integralmente para `RedHex` (`redhex-*`, `REDHEX_*`).
- [ ] **Upstream sem histórico comum:** o `jaxe` foi republicado como um único commit raiz (`a60ac138`, crates `jaxe-*`). O `main` fica congelado em `2dc89da`; o jaxe passa a ser referência portada à mão via `git show`.
- [ ] **Exposição do `origin`:** publicar backup completo em `https://codeberg.org/snaked/redhex.git` e criar repositório novo limpo no GitHub (sem vínculo de fork).
- [x] Fixes de workspace e testes: `xtask` runtime `CARGO_MANIFEST_DIR` (`8840a0b3`), coalescing em `Shadow::take_dirty` (`6da96d66`) e política `xtask` 100% verde.
- [x] Setup de `.refs/` (`scripts/setup-refs.ps1`) e guia mestre RDNA 4 ([docs/guides/rdna4-optimization-guide.md](docs/guides/rdna4-optimization-guide.md)).

### Phase 1 — Smart Allocation & Frame Pacing (16 GB VRAM + 32 GB RAM, RT Off)
- **Track 1A — Launcher & Presets (`release/RedHex.ps1`, `release/profiles.json`, `tools/launcher/Services/EnvCatalog.cs`)**
  - [x] Budget de `16 GB` VRAM (`auto`) + tier `32 GB` RAM com `REDHEX_PRESSURE_PHYSICAL=1` (`bf5c697`).
  - [x] `REDHEX_PIPELINE_WAIT_MS=16` + `warm --used` no `PLAY` mantendo `REDHEX_COMPUTE_WAIT_MS=5000` e `Warm Shaders` completo (`dff7bbf8`).
  - [ ] Auditar defaults (`REDHEX_INPLACE_MB`, `REDHEX_WINDOW_BUDGET_MB`, `REDHEX_CARD_BUFFERS_MIN_MB`, `REDHEX_CARD_BUFFERS_MB`, `REDHEX_THIN_THREADS`, `REDHEX_UNDER_THREADS`, `REDHEX_LAND_THREADS`) com testes A/B em Series X vs Series S.
- **Track 1B — Residency & Pool Budgets (`crates/redhex-gpu/src/residency.rs`, `pool.rs`, `host.rs`)**
  - [ ] Ajustar histerese e retenção de blocos sobressalentes (`send::trim` / `Darner` `0c8c2092` se necessário).
  - [ ] Dimensionar headroom DXGI em 16 GB (testar `Darner` `3fed39f8`).
- **Track 1C — Texture Streaming & Pressure (`crates/redhex-gpu/src/resource.rs`, `texture.rs`, `texlate.rs`)**
  - [x] Escalar `REDHEX_TEXTURE_MAX` por tier DXGI (`2048` em 16/24 GB) (`2d5c1d6`).
  - [ ] Validar qualidade de mips em sessões reais (`REDHEX_PRESSURE_LEVELS` vs VRAM livre).

### Phase 2 — Clean-Room CPU, Copy & Submission Optimizations
- **Track 2A — Fast Host Copies & Landing (`safecopy.rs`, `land.rs`, `shadow.rs`)**
  - [x] SSE2 `< 1 KiB` atrás de `REDHEX_SMALL_COPY` (`5070700`) e `copy_all` paralelo (`22ebf2e`).
  - [ ] Medir impacto em frame time. `card_batch` (**PR 2**), `OnceLock` de threads (já presente) e `unordered_now_kb` integrados em `dev` (**PR 1–2**).
- **Track 2B — Descriptor Table & `RemapQueue` Contention (`descriptor/host.rs`, `watch.rs`)**
  - [x] Coalescing do `RemapQueue` (`97bd4d2`).
  - [x] `guard_ahead` (`dd8c48ab`) e `heap_used` (`66124155`) integrados em `dev` (**PR 1**); falta perfilar locks remanescentes durante streaming pesado.
- **Track 2C — Async Submit & Lazy Copy-Back**
  - [x] *(merge `cbf5f482`)* Portar `submit_split` / `ask_first` / `off_line` (`foxhound` `662ed959` + `1af17abf` no **PR 3**, atrás de `REDHEX_...` + replay/Debug Layer).
  - [ ] Evoluir para os Pilares 1 e 2 da Fase 5 guiado pelos achados do `redhex-rhi`.

### Phase 3 — Stability, Controls & Diagnostics
- **Track 3A — AMD Compiler Stability & Clean-Room Shader Fixes (`crates/redhex-shader/`)**
  - [x] Fix de crash `0xc0000005` + tabela `VIEW_SIZES` (`1 << 22`) com `TRANSLATOR_VERSION = 6` (`dc3cdfb`, `96d07b9`).
  - [ ] Lote de Shaders v7: ver **PR 4**; Lote v8 (Wave 2): ver Phase 6.
- **Track 3B — Controls, Overlay & Diagnostics**
  - [ ] Injetar marcadores PIX (`WinPixEventRuntime` em `list.rs`) para capturas RGP/PIX e integrar relatórios do `rgd.exe` com `tdr.rs`.
  - [ ] Polir controles KBM, overlay F3, QoL (`c3999960`) e fluxo `REDHEX_D3D12_DEBUG=1` (GBV + DRED).

### Phase 4 — RHI Layer Replacement (`redhex-rhi`)
- **Track 4A — Isolated Crate & Shadow Verification (`=check` mode)**
  - [x] Hooks isolados em `crates/redhex-rhi` (`0ed02a2`).
  - [ ] Validar em `=check` antes de qualquer ativação padrão.
- **Track 4B — Full Descriptor Notification & Main Heap Split**
  - [x] Layer 1 completa (`REDHEX_LAYER_DESCRIPTORS=0|1|check`, exclusão mútua com `REDHEX_PORT_DESCRIPTORS`) (`0ed02a2`, `30a0ac2`).
  - [ ] Medir `=check` e `=1` na RX 9070 XT vs `REDHEX_PORT_DESCRIPTORS=1`.
- **Track 4C — Constant Ring & Streamed Texture Lifecycle**
  - [ ] Avaliar `REDHEX_PORT_CONSTANTS=0` como baseline e portar Constant Ring de 8 MiB diretamente em host upload memory (`GPU_UPLOAD` / ReBAR).
  - [ ] Upload linear de texturas e liberação de páginas streamed na CPU após upload (`OfferVirtualMemory` / `MEM_RESET`).
- **Track 4D — Inline Command Packet Batch Decoding**
  - [ ] Batch-decoding de packets inline para cortar overhead de chamadas virtuais na CPU (**não** portar Layer 2 enquanto houver flash branco).

### Phase 5 — Reforma Arquitetural de Memória e Sincronização *(5 Pilares, Opt-In)*
Implementação em tracks opt-in (`REDHEX_...`), detalhada em [docs/guides/rdna4-optimization-guide.md](docs/guides/rdna4-optimization-guide.md):
1. **Pilar 5 — GPU Compute Detiling *(começar aqui)*:** subir bytes crus console-tiled para VRAM e executar detiling em Compute Shader Wave32, reduzindo commit de ~33 GB para ~14–16 GB.
2. **Pilar 1 — Coerência Lazy `GPU_OWNED`:** marcar páginas escritas pela GPU como `PAGE_NOACCESS`, capturar leituras reais via VEH com heurística anti-ping-pong e eliminar ~98% dos copy-backs ociosos.
3. **Pilar 2 — Pipelining Assíncrono Real:** evoluir o **PR 3** + Pilar 1 para remover bloqueios síncronos por submissão via timeline fences e versionamento de buffers dinâmicos.
4. **Pilar 3 — 64 KiB Tiled VRAM Geral:** estender `CreateReservedResource` (já existente para mipmaps em `tiles.rs` via `REDHEX_LEVELS_ON_DEMAND=1`) para buffers shadow em VRAM real alimentados por fila `COPY`, minimizando `UpdateTileMappings` e usando `AliasingBarrier` corretamente.
5. ~~**Pilar 4 — Shaders Sem Instrumentação de Dirty-Mark**~~ *(no-op nesta base)*: o tradutor não emite atomics de dirty-mark (nenhuma ocorrência em `crates/redhex-shader`; os atomics emitidos são os do próprio título). A detecção de escrita é do host (`watch.rs` / `shadow.rs`) e é tratada no Pilar 1.

### Phase 6 — RDNA 4 Específico, Agility SDK, Streaming & Lote de Shaders v8
Ganhos específicos de GFX12 (o Lote v7 / **PR 4** é só correção). Lanes em worktrees próprias; ordem pela posse dos hot files.
- **Lane 6A — Ocupação de Compute (`feat/rdna-compute-occupancy`, pode rodar em paralelo ao PR 4):**
  - [x] *(merge `edad7106`, opt-in `REDHEX_AMBIENT_TILED`: port de `c1722252` + fixes `4f30610c`, `369af03b`; redução em árvore de 64 threads + tiles 16×8 com fixture diferencial contra o caminho escalar; A/B de GPU pendente)* `ambient.rs`: `mean()` em `numthreads(1,1,1)` com loop serial → grupo de 64 com redução `WaveActiveSum` + LDS; `gather` 8×2 (16 lanes) → 8×4 / 8×8.
  - [ ] Conferir se o `numthreads(1,1,1)` de `host/place.rs` roda fora de teste.
- **Lane 6B — Pilar 5 + Tight Alignment (`feat/gpu-detile`, *próxima*):**
  - [x] *(merge `f4358cf2`, lane XOR: endereçamento XOR GFX10.3 (`_X`/`_T`) criado — `d8026075`/`1b1ad182` Davide, `a2311837` Manley.B de cool_fox `d9f3ea6f8`, tabelas addrlib/Mesa MIT — e ligado ao readback (`resource::title_texture` com início alinhado ao bloco) e ao `xg`; follow-up restante: conferir água/barcos no jogo; feito em `feat/xor-vectors`: teste-hash contra addrlib para todos os `_X`/`_T` (12 famílias × 2 consoles, 16 casos com cauda/array/3D espesso e fino, além do digest XCL do mapa de altura do oceano) e readback destravado para os modos verificados (`Layout::xor_verified`))* Detile XOR rápido na CPU (`Darner` `7483a7b8`, Alilou92: 3,8–4,5×, byte a byte igual).
  - [x] *(merge `81282082`, opt-in `REDHEX_GPU_DETILE`: `e1dc7703` portado em 4 commits; `d574508b` absorvido, `308fe0ff` não se aplica (sem pool de buffer linear); `c291db80` já presente (`texture/ahead.rs`), `018bd421` não se aplica (`Deferred` sem `clear()`), `1eeb987e` portado no merge `1218d4b6`; A/B 2026-11-30, RX 9070 XT, Series S 1080p: **negativo**, frametime pior e instável mesmo parado (~27 → ~33 ms médio, p99 ~50 → ~100+ ms); parado, ~90 texturas/s de ~4 MB (≈1,5/frame, um nível só) são copiadas inteiras e detiladas no card a cada frame. Próximo passo: manter na CPU texturas reescritas todo frame (o card só para upload inicial/grande), portar `1eeb987e` e medir de novo; deixar desligado até lá. Merge `1218d4b6`: texturas reescritas de novo em ≤ 1 s e ≤ 8 frames voltam à CPU (≥ 16 MB ficam no card), contadas junto das que "não puderam" na linha do card; `1eeb987e` portado; **re-medir `REDHEX_GPU_DETILE=1`**)* Detiling em compute opt-in (`Darner` `e1dc7703`, wike1701, originalmente `3461f52`) + fixes `c291db80`, `d574508b`, `1eeb987e`, `308fe0ff` e a parte de detiles de `018bd421`; teste WARP byte a byte CPU = GPU e `replay.rs`.
  - [x] *(merge `1218d4b6`, opt-in `REDHEX_TIGHT_ALIGNMENT=1` + consulta de suporte: texturas placed do pool e committed do host; buffers ficam para depois do PR 3 (criados em `host.rs`); A/B pendente)* *Tight Alignment* (`.refs/DirectX-Specs/d3d/D3D12TightPlacedResourceAlignment.md`) na criação de texturas/buffers pequenos (mesmos arquivos, por isso na mesma lane).
- **Lane 6E — DirectStorage (`feat/dstorage`, `crates/redhex-hle/src/modules/dstorage.rs` + `redhex-formats/src/bcpack.rs`; não é hot file, pode rodar em paralelo):**
  - [x] *(merge `40e4fdfe`)* Correção (`Darner`; confirmar ausência no `dev` antes de portar): `b5327115` (BC2 completo + fim de lane do BCPack, texturas), `69f82ff0` (referência ao arquivo retida durante leituras na fila), `4d601719` (share de escrita/deleção ao reabrir), `edb0b5c9` (falha sinaliza o evento de erro da fila).
  - [x] *(merge `40e4fdfe`; `5b7ce88b` ficou ligado por padrão como na referência, desligar com `REDHEX_DSTORAGE_BUFFERS=0`)* Throughput atrás de switch: `3bb4ca4c` (poll de status pendente espera em vez de girar), `73b923c6` (leitura maior que o staging libera a próxima lane), `5b7ce88b` (reuso de buffers por worker); diagnóstico `c298e898` (comandos travados).
  - [ ] A/B sem código de `REDHEX_DSTORAGE_IO` (`handles` padrão vs `overlapped` / `direct`) e `REDHEX_DSTORAGE_STAGING_MB` em NVMe (pop-in, tempo até nitidez, CPU Busy); definir o padrão do launcher.
  - Fora desta lane: `8bd49cdc` (toca `watch.rs`, junto do Pilar 1); BCPack em GPU (item de Streaming abaixo); DirectStorage nativo de PC (`502ddaef`: só GDeflate na GPU, dados do título são zlib/BCPack, exige `Cargo.toml`).
- **Lane 6C — Enhanced Barriers & Cópias (`feat/enhanced-barriers`, após o PR 3 por tocar o caminho de submit):**
  - [x] *(fase 1, `feat/enhanced-barriers`)* Opt-in `REDHEX_ENHANCED_BARRIERS=1` (desligado a menos que `1`; efetivo só com `crate::enhanced::supported` + lista `ID3D12GraphicsCommandList7`, senão o caminho legado exato): helpers em `crate::enhanced` (`wanted`, `list7`, barreiras de buffer/global com `SYNC`/`ACCESS` precisos, sem transição de estado em buffers) com testes unitários + emissão validada na debug layer; migrados `host/card_steps.rs`, `host/upcheck.rs`, `host/place.rs`, `ambient.rs` + `lightprobe.rs` (`uav_barrier`), `indirect/batch.rs` (unificado com `REDHEX_CLAMP_ENHANCED`, comportamento dela preservado) e `indirect.rs` (clamp avulso). Texturas seguem no legado.
  - [ ] Fase 2 (hot files, serializar; contagem e tipo no relatório da fase 1): `host.rs`, `texture.rs`, `resource.rs`, `tiles.rs`, `pool.rs`, `residency.rs`, `shadow.rs`, `watch.rs`, `descriptor/host.rs`, `replay/`.
  - [ ] Migrar as ~117 chamadas `ResourceBarrier` legadas, começando pelos pontos quentes (`host/rec.rs`, `host/send.rs`, `host/card_steps.rs`, `host/upcheck.rs`), com `SYNC`/`ACCESS` precisos e sem transições de estado em buffers; opt-in + replay + `REDHEX_D3D12_DEBUG=1`.
  - [ ] Cópia textura → buffer → textura de `host.rs` substituída por `RelaxedFormatCasting` / formatos castable (`CreateCommittedResource3`); também reduz `TYPELESS` e preserva DCC.
  - [ ] Cópias pesadas na fila `COPY` (SDMA) em paralelo ao 3D, base do Pilar 3.
- **Lane 6D — Descriptors (`descriptor/host.rs`, hot file, serializar):**
  - [ ] `DYNAMIC` (hoje `1 << 18`, dimensionado pelo teto de 1M views da NVIDIA) calculado a partir do limite sondado por `probe_view_limit`.
  - [ ] Manter `root.rs` < 13 DWORDs com *Static Samplers*; concluir `CopyDescriptorsSimple`/bindless (SM 6.6) e *Incrementing Constants* em `indirect.rs`.
- **Lane 6F — Clamp prefix & Filtro de probes (`indirect/batch.rs`, `ambient.rs`; sem hot file de submit, pode rodar em paralelo):**
  - [x] Opt-in `REDHEX_CLAMP_PREFIX=1` (desligado a menos que `1`; só com `REDHEX_INDIRECT_REST=1`, senão o loop de retry legado): o clamp em lote soma os custos fora do loop de retry e move o orçamento com um CAS por grupo de 64 (gasto, recusas e diagnósticos idênticos ao retry, validados por teste CPU + teste WARP nos dois modos); o define faz parte do PSO, então ligado/desligado é sempre um pipeline novo, nunca reaproveito (portado de `Skrills68/Valhalla-xmem` `9f573f8` por lobomfz).
  - [x] Opt-in `REDHEX_AMBIENT_FILTER=1` (nível; desligado quando ausente ou `0`): o stand-in da luz indireta (`raise`) mantém os filtros magenta e azul-violeta de sempre e passa a zerar também probes verde-neon (verde > 1,8x o maior entre vermelho e azul, e > 0,05) quando o nível passa de `0,5`; o nível viaja na 16ª constante do root (15 → 16 DWORDs), então o PSO muda junto, sem reaproveito entre níveis (portado de `Skrills68/Valhalla-xmem` `5a60834` por lobomfz, origem coastingVI via peer Linux fork).
- **Lote de Shaders v8 — Wave 2 (`TRANSLATOR_VERSION` 7 → 8, após o PR 4):**
  - [ ] SM do host 6.6 → 6.8 com `WaveSize(min, max, preferred)` (decisão pelo driver; **não** forçar wave32 global) e PSV0 conforme `.refs/DirectX-Specs/d3d/HLSL_ShaderModel6_8.md`; avaliar wave ops com helper lanes (SM 6.7).
  - [ ] Validar DXIL com `dxc`/`dxil.dll`, VGPR/ocupação GFX12 com `rga.exe` e `redhex-shader --lib -- --test-threads=1`.
- **Streaming & Upscaling:**
  - [ ] BCPack em Compute Shader via Async Compute integrado a `dstorage.rs` (referências clean-room `POMXARK/bcpack-gpu-hlsl`, `POMXARK/bcpack-gpu-sdk` e `Ahmet-Dedeler/bcpack-rs` em [docs/ops/reference-repositories.md](docs/ops/reference-repositories.md), opt-in via `REDHEX_...=0|1`).
  - [x] FSR 4 (4.1.2, oferecido pelo driver) já ativo em `fidelityfx.rs`: `REDHEX_FSR_PC=1`, `REDHEX_FSR_4K` (Series X, Performance no launcher) e `REDHEX_FSR_VERSION=3` como fallback FSR 3.1. O snapshot Whiplash/AMD tem um subconjunto disso (sem frame generation): nada a portar.
  - [ ] Medir os presets de `REDHEX_FSR_4K` (quality/balanced/performance) com e sem frame generation: Native FPS (FG OFF) separado do Displayed FPS (FG ON), p95/p99 e VRAM.
  - [ ] Opcional: teste do `fidelityfx` com entrada `R9G9B9E5_SHAREDEXP` (alvo HDR empacotado do título), como no snapshot.
  - [ ] Constant Ring em `GPU_UPLOAD` (Track 4C) e depth 32-bit direto.
- **Ray Tracing:** movido para a **Phase 7**.

### Phase 7 — Ray Tracing por Hardware (RDNA 4 Ray Accelerators) & Port do Snapshot Whiplash/AMD
Perfil primário continua **RT off**; esta fase cria um perfil **RT on** opt-in (switch `REDHEX_...` desligado por padrão) que troca a travessia emulada em compute (`bvh.rs`, `emit/intersect.rs`) por estruturas DXR nativas e `RayQuery`.

**Fonte principal: snapshot Whiplash/AMD** (fork de `jaxe`, GPL-3.0, recebido como código-fonte **sem histórico git**; impressão digital SHA-256 do conteúdo `bee7a7075a69b070`, `TRANSLATOR_VERSION = 15`). Regras do port:
- Clean-room por leitura: nunca compilar nem executar o snapshot; portar módulo a módulo para `feat/hwrt-*` a partir de `dev`.
- Sem hash de commit disponível: o crédito no commit e em [CREDITS.md](CREDITS.md) cita "Whiplash/AMD snapshot `bee7a7075a69b070`", o arquivo de origem e a equipe Whiplash (autores individuais desconhecidos).
- A base do snapshot é anterior a partes do `dev` (removeu `framegen.rs`, `wc.rs`, `census.rs` e outros): portar só os módulos novos, nunca sobrescrever arquivos inteiros.
- O alvo deles é 4K + RT com 64 GB de RAM; aqui o critério é caber em 32 GB / 16 GB VRAM.

- **Track 7A — Diretório de memória do título (`memory.rs`, pré-requisito):**
  - [ ] Diretório de páginas de 64 KiB lido por shaders (cópia → offset), arenas para páginas fora de buffers e faults lidos de volta uma vez por frame (página ausente = acesso perdido no frame atual).
  - [ ] Pré-carregar as páginas que cada dispatch do builder nomeia (root views, UAVs, root constants com endereço, instâncias do top level). Também serve de referência para o Pilar 3.
- **Track 7B — Cópias DXR a partir das entradas (`hwrt.rs`, modo 1):**
  - [ ] Montar BLAS/TLAS de PC a partir dos vertex/index buffers que o título entrega ao builder.
- **Track 7C — Cópias DXR a partir das estruturas do console (`hwcopy.rs`, modo 2):**
  - [ ] BLAS: ler o header de 64 bytes, depois as folhas (até 2 triângulos por nó de 64 bytes) pelo diretório; geometrias opaca/não opaca; primitivo `2i + k` mapeia de volta para o nó do console.
  - [ ] TLAS: nós de instância do console → `D3D12_RAYTRACING_INSTANCE_DESC` (transform inverso world-to-object; `InstanceContributionToHitGroupIndex = j`).
- **Track 7D — Tradutor (`redhex-shader`, lote próprio de `TRANSLATOR_VERSION`):**
  - [ ] Patch dos programas de trace para `RayQuery` (`ir::hwrt_patch`, `emit/intersect.rs`); os demais mantêm a travessia emulada.
  - [ ] `bvh_builder.rs` do HLE e ajustes de builder (barreiras, cópia, sweep) conforme o snapshot.
- **Track 7E — Validação:**
  - [ ] Modo de checagem que compara hits DXR com a travessia emulada; `REDHEX_D3D12_DEBUG=1` (GBV + DRED); zero TDR.
  - [ ] A/B RT off vs RT on: Native FPS (FG OFF), p95/p99, VRAM e commit.
  - [ ] Depois: SER (SM 6.9) e DXR 1.2, consultando `.refs/DirectX-Specs/`.
- **Investigação — "carrega melhor os assets" (relato de usuário, sem medição):**
  - [ ] Os candidatos óbvios de streaming do snapshot (`claim_upload`, `prefill_levels`, seção de título `SEC_RESERVE` em `xmem.rs`, `kernel_will_write` em `dstorage.rs`, descarte por RAM ociosa) **já existem no `dev`**. Diferenças restantes estão em `texture.rs`, `texture/ahead.rs`, `upload.rs` e `xmem.rs` (o snapshot é menor, com muitas remoções).
  - [ ] Reproduzir com A/B na mesma rota (pop-in, texturas em baixa e tempo até nitidez), cache quente, registrando RAM e versão do Adrenalin. Só portar se a diferença se confirmar e for isolada em um módulo.

---

## Entrega & Empacotamento (Release)

- [x] **`scripts/package-release.ps1`:** um comando de uma árvore limpa ao zip `dist\RedHex-<version>.zip`. Recusa árvore suja e `redhex.exe`/`cargo`/`rustc`/`MSBuild` em execução (pasta `target` compartilhada e GPU são de um processo por vez, `AGENTS.md`), roda `cargo test --offline --locked -p xtask` e `cargo xtask policy`, constrói `redhex.exe`, publica o launcher WPF self-contained single-file, monta o payload (`redhex.exe`, launcher, `release\*.ps1|*.cmd`, `profiles.json`/`switches.json`/`log-rules.json` quando existem, `presets\`, `D3D12\`, `fidelityfx\`, `LICENSE`, `CREDITS.md`, `README.md`), roda o gate de asset-policy sobre a pasta de staging, escreve `release-manifest.json` e `SHA256SUMS.txt` e zipa com tabela de resumo. Nada é baixado: `D3D12\` vem de `cargo xtask agility` ou de `<repo>\D3D12\`, `fidelityfx\` dos redistributáveis AMD postos à mão; caminho ausente interrompe com a lista de locais procurados (`-AllowIncomplete` só para smoke-test).
- [x] **Launcher WPF, Verify / Repair:** lê `release-manifest.json` no início (versão, commit, hora de build, nº de arquivos) e, ao clicar, confere tamanho e SHA-256 de cada arquivo, nomeando os ausentes e alterados. Sem download automático: a mensagem manda extrair o zip de novo.
- [x] **`release/RedHex Launcher.cmd`:** inicia o launcher WPF quando há um ao lado; sem ele, cai no `RedHex.ps1` com o console oculto como antes (`--no-gui` continua chegando ao `.ps1`).
- [x] **L2 (rebrand):** o launcher WPF (`tools/launcher/RedHexLauncher.csproj`) e toda a árvore já estão unificados sob `RedHex` (`RedHex Launcher.exe`, `RedHex Launcher.cmd`, `RedHex.ps1`, `redhex.exe`, `REDHEX_*`).
- [x] **Inputs de release no repo:** `release/profiles.json` e `release/switches.json` são gerados do catálogo em `tools/launcher/Services/EnvCatalog.cs` (os testes `ReleaseDataTests` falham se divergirem; regenere com `LAUNCHER_REGEN_DATA=1`). `log-rules.json` vem da lane do launcher.

---

## Definition of Done & Protocolo de Benchmark

Todo PR visando `dev` deve registrar:
1. **Build, política e testes:** `cargo test --offline --locked -p xtask`, `cargo xtask policy` e suítes relevantes (`-- --test-threads=1` para `redhex-gpu` / `redhex-shader`) 100% verdes com 0 warnings em `--release`.
2. **Integridade determinística:** `crates/redhex-gpu/tests/replay.rs` (sem divergência de pixels) para mudanças em sincronização, memória ou detiling; validação com `dxc.exe` e `rga.exe` se houver mudança de shader.
3. **Execução A/B controlada (mesma rota, cache quente, `PresentMon`):**
   - Reportar **Native FPS (FG OFF)** estritamente separado de **Displayed FPS (FG ON)**.
   - Reportar `CPU Busy` vs `GPU Busy`, frame time median, **p95 / p99**, peak VRAM e peak Windows Commit.
   - Zero TDRs/device removals (com `TdrDelay` ajustado no dev e D3D12 Debug Layer/GBV/DRED quando aplicável) e zero regressões visuais.
