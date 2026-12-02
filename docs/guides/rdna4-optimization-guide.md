# RedHex — Guia Mestre de Otimização para Agente CLI (RX 9070 XT / RDNA 4)

Este documento define o alvo de hardware, a base local de documentação/SDKs (`.refs/`), as ferramentas de linha de comando, o fluxo de validação e o roteiro de prioridades técnicas para otimizar o fork `jaxe` visando **60+ FPS nativos** em títulos pesados de Xbox Series X no PC, com foco primário em **RT off** e compatibilidade limpa com o upstream.

> Para a fila prática de execução e ordem de PRs, consulte [ROADMAP.md](../../ROADMAP.md).

---

## 1. Hardware Alvo e Ambiente

* **GPU:** AMD Radeon RX 9070 XT (Arquitetura **RDNA 4 / GFX12**).
* **CPU / Memória:** Ryzen 7 9800X3D · **32 GB RAM**.
* **Características-chave:**
  * **Wave32 nativo** (evitar emulação desnecessária de Wave64).
  * **16 GB VRAM** com **Resizable BAR (`GPU_UPLOAD`)** habilitado sobre **PCIe 5.0**.
  * **RT Accelerators** de nova geração (DXR 1.1 / 1.2) e aceleradores de matriz (**WMMA**) para FSR 4.
* **API Alvo:** DirectX 12 com **Agility SDK** (`D3D12SDKVersion = 620` em `crates/redhex-gpu/src/agility.rs` e `apps/redhex/src/agility.rs`; `windows = 0.62.2` em `Cargo.toml`).
* **Linguagem / Workspace:** Rust (workspace `jaxe`, com hook crate isolado `crates/redhex-rhi`).

---

## 2. Documentações e SDKs Oficiais (Pasta `.refs/`)

**REGRA CRÍTICA:** Nunca chute assinaturas, enums, structs ou flags de APIs recentes do D3D12, GDK ou FidelityFX. Sempre consulte os arquivos locais em `.refs/` (pasta ignorada no `.gitignore`, populada via `.\scripts\setup-refs.ps1`) antes de escrever código.

| Categoria | Recurso / Repositório | Origem | Status Local em `.refs/` & Uso pelo Agente |
| :--- | :--- | :--- | :--- |
| **DirectX 12 Specs** | `DirectX-Specs` (Markdown) | `github.com/microsoft/DirectX-Specs` | **Presente** (`DirectX-Specs/`). Regras exatas de *Enhanced Barriers*, *GPU Upload Heaps*, *Tight Alignment*, *Tiled Resources*, *ExecuteIndirect* e *SM 6.8/6.9*. |
| **Agility SDK** | `Microsoft.Direct3D.D3D12` (NuGet) | `nuget.org/packages/Microsoft.Direct3D.D3D12` | **Presente** (`agility-sdk/`, v`1.722.1-preview`). Consultar `build/native/include` (`d3d12.h`, `d3dx12.h`) para conferir assinaturas exatas de interfaces novas (`ID3D12GraphicsCommandList10+`). |
| **Microsoft GDK** | `GDK` (Público) | `github.com/microsoft/GDK` | **Presente** (`GDK/`). Referência pública de APIs Xbox (`XMem`, `XAsync`, `GameInput`, `XGameRuntime`) usadas em `crates/redhex-hle`. |
| **DirectStorage** | `Microsoft.Direct3D.DirectStorage` | `nuget.org/packages/Microsoft.Direct3D.DirectStorage` | **Presente** (`directstorage-sdk/`, v`1.4.0`). Headers (`dstorage.h`) e specs de filas de descompressão na GPU para otimizar `dstorage.rs` e `bcpack.rs`. |
| **PIX Runtime** | `WinPixEventRuntime` (NuGet) | `nuget.org/packages/WinPixEventRuntime` | **Presente** (`winpix/`, v`1.0.240308001`). Headers para marcadores nomeados de captura no PIX / RGP. |
| **Rust Win32/D3D12** | `windows-rs` Docs | `github.com/microsoft/windows-rs` | **Presente** (`windows-rs/` sparse `Direct3D12` + `Dxgi`). Conferir se structs/interfaces do Agility SDK já existem no crate `windows` (`0.62.2`) ou exigem binding FFI mínimo. |
| **AMD FidelityFX** | `FidelityFX-SDK` | `github.com/GPUOpen-Effects/FidelityFX-SDK` | **Indisponível** (`Repository not found` / código 128 ao clonar via `.\scripts\setup-refs.ps1`; pulado com aviso). Headers e integração oficial de FSR 4 / ML Upscaling e Frame Generation para `fidelityfx.rs`. |
| **BCPack GPU (HLSL)** | `bcpack-gpu-hlsl` | `github.com/POMXARK/bcpack-gpu-hlsl` | **Presente** (`bcpack-gpu-hlsl/`). Referência clean-room de shaders HLSL (`shaders/`), `sdk/` e `src/` para decodificação BCPack em compute. |
| **BCPack GPU (SDK)** | `bcpack-gpu-sdk` | `github.com/POMXARK/bcpack-gpu-sdk` | **Presente** (`bcpack-gpu-sdk/`). Referência clean-room em Rust/HLSL (`include/`, `shaders/`, `src/`, `tests/`) para integração de descompressão BCPack na GPU. |
| **BCPack Rust** | `bcpack-rs` | `github.com/Ahmet-Dedeler/bcpack-rs` | **Presente** (`bcpack-rs/`). Implementação e testes de referência clean-room em Rust (`src/`, `tests/`, `docs/`) para formato BCPack. |
| **AMD RDNA / GFX12** | **RDNA Performance Guide** e **ISA Reference Guide (GFX12)** | `gpuopen.com/manuals/` | **Pendente** (download manual em `.refs/amd-docs/`). Regras de hardware da 9070 XT (Wave32, ocupação de VGPRs, Root Signature < 13 DWORDs, compressão DCC). |

---

## 3. Ferramentas de CLI (Loop de Validação e Profiling)

Ferramentas disponíveis localmente em `.refs/tools/` ou recomendadas no `PATH` do Windows:

* **`dxc.exe` + `dxil.dll` (DirectX Shader Compiler):** **Presente localmente** em `.refs/tools/dxc/bin/x64/` (`v1.9.2609`). Valida binários DXIL emitidos por `redhex-shader` e compila compute shaders novos (ex.: *GPU Compute Detiling* e decodificador *BCPack*).
* **`PresentMon.exe` (PresentMon CLI):** **Presente localmente** em `.refs/tools/presentmon/PresentMon-2.6.0-x64.exe` (`v2.6.0`). Medição objetiva de **FPS nativo vs frame time (median / 1% low / p95 / p99), CPU Busy vs. GPU Busy** em CSV antes e depois de cada otimização.
* **`rga.exe` (Radeon GPU Analyzer):** Instalar via *AMD Radeon Developer Tool Suite* no `PATH`. Analisa shaders mirando **GFX12 (RDNA 4)** e reporta uso de **VGPRs, SGPRs, register spills e ocupação**.
* **`rgd.exe` (Radeon GPU Detective) e RGP:** Instalar no `PATH` para relatórios em texto/JSON de crashes e page faults de GPU (integrar com a análise de `tdr.rs`).
* **`pixtool.exe` (PIX on Windows):** Automação de capturas de frame e extração de métricas via CLI.
* **Ferramentas Rust:** `cargo-nextest` (opcional no `PATH`) e `samply` (profiling de CPU em `host.rs`, `watch.rs`, `shadow.rs`).

---

## 4. Infraestrutura Crítica de Desenvolvimento e Debug

Antes de alterar sincronização ou modelo de memória, respeite estas 6 regras de infraestrutura:

1. **Sistema de Replay do Repositório (`redhex-gpu/src/replay/`):**
   * Use `diverge.rs`, `pixel.rs` e `crates/redhex-gpu/tests/replay.rs` como rede de segurança determinística. Toda alteração em *Async Pipelining*, *Tiled VRAM* ou *Compute Detiling* deve passar pelos testes de replay e comparação de pixels sem regressões visuais.
2. **D3D12 Debug Layer, GBV e DRED:**
   * Manter suporte acionável via variável de ambiente (`REDHEX_D3D12_DEBUG=1` em build `diag` com `--features diagnostics`, além de `REDHEX_D3D12_WARP` para referência determinística) para **D3D12 Debug Layer**, **GPU-Based Validation (GBV)** e **DRED** (*Device Removed Extended Data*, identificando o comando exato de um TDR).
3. **Agrupar bumps de `TRANSLATOR_VERSION` em lotes de shaders:**
   * Alterações em `crates/redhex-shader` que mudam o código gerado entram só no lote ativo (v7 = PR 4 `feat/shader-rdna4`; v8 = Wave 2), com um único bump por lote, para evitar re-aquecimentos repetidos do cache.
4. **Marcadores PIX (`WinPixEventRuntime`):**
   * Injetar marcadores nomeados (`PIXBeginEvent` / `PIXEndEvent`) por passe/submissão em `crates/redhex-gpu/src/list.rs` para que capturas no RGP e PIX sejam legíveis.
5. **Ajuste de `TdrDelay` no Ambiente Dev:**
   * No registro do Windows (`HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers`), manter `TdrDelay` em `10`–`15` segundos durante testes pesados de shader/pipelining para evitar falsos positivos de timeout de 2s do driver.
6. **Bindings no `windows-rs` (`Cargo.toml`):**
   * Antes de usar APIs novas do Agility SDK (ex.: `ID3D12GraphicsCommandList10+`, `D3D12_HEAP_TYPE_GPU_UPLOAD`, tight alignment), verificar em `.refs/windows-rs/` se `windows = 0.62.2` já expõe o símbolo. Caso contrário, consultar `.refs/agility-sdk/` e declarar apenas os GUIDs/structs mínimos via FFI (sem alterar `Cargo.toml`/`Cargo.lock` sem necessidade).

---

## 5. Prioridade Máxima: Reforma Arquitetural de Memória e Sincronização (5 Pilares)

O gargalo principal atual não é falta de poder da GPU, e sim a ponte pessimista de memória unificada (UMA). Todas as frentes abaixo devem ser implementadas como **tracks isoladas e opt-in** (via flags `REDHEX_...`) para facilitar A/B testing, debug e sincronização com o upstream.

### Pilar 5 (Começar por aqui — Baixo risco, alto retorno imediato): GPU Compute Detiling
* **Problema:** A CPU queima núcleos fazendo detiling de texturas RDNA 2 em staging buffers gigantes (~33 GB de commit).
* **Arquivos-alvo:** `crates/redhex-formats/src/texture.rs`, `crates/redhex-gpu/src/texture.rs`, `crates/redhex-gpu/src/upload.rs`.
* **Ação:**
  1. Fazer upload dos bytes crus (console-tiled) diretamente para a VRAM.
  2. Despachar um Compute Shader enxuto (Wave32) para fazer o detiling diretamente em VRAM.
  3. Reduzir o footprint de RAM de ~33 GB para ~14–16 GB.

### Pilar 1: Coerência Lazy `GPU_OWNED` (`PAGE_NOACCESS` Read-Faults)
* **Problema:** ~98% das escritas da GPU (G-buffers, shadow maps, skinning, indirect buffers) são copiadas de volta para a RAM mesmo que a CPU nunca as leia.
* **Arquivos-alvo:** `crates/redhex-gpu/src/watch.rs`, `shadow.rs`, `host.rs`, `host/upcheck.rs`.
* **Ação:**
  1. Marcar páginas escritas pela GPU como `PAGE_NOACCESS` no espaço de endereçamento da CPU (guiado pelos achados de `redhex-rhi` confirmando ausência de readback de culling e ausência de re-leitura de texturas streamed).
  2. Interceptar leituras reais da CPU via VEH (*Vectored Exception Handler*) e disparar copy-back apenas sob demanda.
  3. **Cuidado obrigatório:** Implementar heurística anti-ping-pong para páginas compartilhadas (queries, ring buffers, física) para evitar tempestades de `VirtualProtect` e *TLB shootdowns*.

### Pilar 2: Pipelining Assíncrono Real (CPU/GPU Overlap)
* **Base já planejada na Track 2C:** Portar `submit_split` / `ask_first` / `off_line` (`foxhound` `662ed959` + `1af17abf`, opt-in) no **PR 3** como primeiro degrau incremental de sobreposição prep/send, validado com `replay.rs` + `REDHEX_D3D12_DEBUG`.
* **Problema completo:** `Host::execute` ainda depende de sincronismo conservador por submissão, limitando o overlap completo entre CPU e GPU.
* **Arquivos-alvo:** `crates/redhex-gpu/src/host.rs`, `queue.rs`, `fence.rs`, `host/send.rs`.
* **Ação:**
  1. Após eliminar copy-backs síncronos (Pilar 1), remover os pontos bloqueantes de `WaitForSingleObject` por submissão.
  2. Sobrepor preparação do frame `N+1` na CPU com execução do frame `N` na GPU usando timeline fences.
  3. Proteger buffers dinâmicos contra race conditions (versionamento / ring buffers).

### Pilar 3: 64 KiB Tiled VRAM (`CreateReservedResource`)
* **Estado atual:** `crates/redhex-gpu/src/tiles.rs` já implementa *levels on demand* com `CreateReservedResource` para mipmaps de texturas atrás de `REDHEX_LEVELS_ON_DEMAND=1`.
* **Problema restante:** Buffers shadow em RAM de sistema (L0) ainda limitam a banda da GPU via PCIe contra centenas de GB/s na VRAM (L1).
* **Arquivos-alvo:** `crates/redhex-gpu/src/tiles.rs`, `memory.rs`, `resource.rs`.
* **Ação:**
  1. Estender o mapeamento 1:1 das páginas físicas de 64 KiB do Xbox Series X para buffers shadow usando *D3D12 Tiled Resources* (`CreateReservedResource`, tile de 64 KiB) em VRAM real.
  2. Alimentar uploads via fila dedicada `D3D12_COMMAND_LIST_TYPE_COPY`.
  3. **Cuidado obrigatório:** Minimizar chamadas redundantes de `UpdateTileMappings` e emitir `AliasingBarrier` corretamente para evitar TDRs.

### Pilar 4: Shaders Sem Instrumentação de Dirty-Mark *(no-op nesta base)*
* Verificado após o Lote de Shaders v7: o tradutor (`crates/redhex-shader`) não injeta atomics de dirty-mark; os atomics emitidos são os do próprio título. A detecção de escrita da GPU fica no host (`watch.rs`, `shadow.rs`) e é endereçada pelo Pilar 1. Ganho de ocupação nos shaders vem do Lote v8 (SM 6.8 `WaveSize` range, wave ops com helper lanes do SM 6.7), validado com `rga.exe` mirando GFX12.

---

## 6. Prioridade 2: Otimizações Específicas para RDNA 4 e Agility SDK

### Memória e Uploads
* **GPU Upload Heaps (`D3D12_HEAP_TYPE_GPU_UPLOAD`):** Já ativo em `host.rs`, `shadow.rs`, `pool.rs` e `residency.rs` quando há ReBAR disponível; próximo passo é estender escrita direta da CPU via PCIe 5.0 para o Constant Ring de 8 MiB (**Track 4C**) e buffers dinâmicos quentes.
* **Tight Alignment:** Avaliar ativação via Agility SDK (conferir specs em `.refs/DirectX-Specs/`) para reduzir desperdício de alinhamento em texturas pequenas.
* **Cópias `Buffer -> Texture`:** Preferir em vez de `Texture -> Texture` nos uploads.
* **Evitar `TYPELESS` / `MUTABLE`:** Inferir formato explícito em `resource.rs` e `texture.rs` sempre que possível para manter compressão de hardware (DCC) ativa na RDNA 4.
* **Depth 32-bit:** Evitar conversões desnecessárias de 32-bit para 24-bit em RDNA.

### Tradutor de Shaders (`redhex-shader`, lote único futuro)
* **Wave32 Nativo / Wave Size Range (SM 6.8):** `WaveSize(32)` já é emitido quando necessário em `emit/lower.rs` / `emit/host.rs`; expandir cobertura para emitir `WaveSize(32)` (ou *Wave Size Range*) sempre que o shader GFX10 não depender estritamente de Wave64.
* **Ray Tracing (DXR Nativo — pós RT-off):** Migrar travessia de BVH (`bvh.rs`, `emit/intersect.rs`) de compute emulado para *Acceleration Structures* nativas do DXR 1.1/1.2, explorando SER (SM 6.9) quando aplicável.

### Comandos, Descritores e Barreiras (`redhex-gpu` / `redhex-rhi`)
* **Enhanced Barriers:** Substituir barreiras legadas em `list.rs` e `queue.rs` por Enhanced Barriers para evitar flushes desnecessários de cache L2 na RDNA 4.
* **Root Signature < 13 DWORDs:** Manter `root.rs` enxuta para evitar spill de user data; usar **Static Samplers** em `sampler.rs`.
* **CopyDescriptors:** `indirect.rs` já utiliza `CopyDescriptorsSimple` em caminhos quentes; migrar loops remanescentes de `CopyDescriptors` e avaliar bindless (`ResourceDescriptorHeap`, SM 6.6).
* **ExecuteIndirect:** Avaliar *Incrementing Constants* (Agility SDK) em `indirect.rs` para evitar reescrita de buffers indiretos na CPU.

### Streaming e Upscaling (`redhex-hle` / `redhex-formats`)
* **BCPack em Async Compute:** Portar a descompressão de `crates/redhex-formats/src/bcpack.rs` da CPU para um Compute Shader rodando em fila de Async Compute integrado ao `crates/redhex-hle/src/modules/dstorage.rs`.
* **FSR 4 (ML Upscaling):** já ativo via driver (FSR 4.1.2) em `crates/redhex-hle/src/modules/fidelityfx.rs` (`REDHEX_FSR_PC`, `REDHEX_FSR_4K`, fallback `REDHEX_FSR_VERSION=3`); o que falta é medir os presets com e sem frame generation.

---

## 7. Checklist de Execução para o Agente

Antes de finalizar qualquer PR ou commit:
1. [ ] Conferiu structs/flags usadas contra `.refs/agility-sdk/`, `.refs/DirectX-Specs/` e `.refs/windows-rs/` (versão `0.62.2` do crate `windows` no `Cargo.toml`)?
2. [ ] Garantiu que `redhex.exe` **não** está em execução antes de rodar `cargo`/`rustc`, e compartilhou `$env:CARGO_TARGET_DIR = "<repo-root>\target"`?
3. [ ] A mudança está atrás de uma flag opt-in (`REDHEX_...`) caso altere sincronização ou modelo de memória?
4. [ ] Não tocou em `crates/redhex-shader` nem em `TRANSLATOR_VERSION` fora do lote de shaders ativo (v7 = PR 4, v8 = Wave 2 no ROADMAP)?
5. [ ] `cargo test --offline --locked -p xtask`, `cargo xtask policy` e os testes unitários relevantes (`-- --test-threads=1` para `redhex-gpu`) passam sem regressões?
6. [ ] Em mudanças de sincronização/memória/pipelining, os testes de replay (`crates/redhex-gpu/tests/replay.rs`) passam sem divergência de pixels?
7. [ ] Se alterou `redhex-shader`, validou o DXIL gerado com `dxc.exe` (`.refs/tools/dxc/bin/x64/dxc.exe`) e verificou VGPRs/spills para GFX12 com `rga.exe`?
8. [ ] Se alterou o hot path de frame (`host.rs`, `list.rs`, `watch.rs`, `shadow.rs`), mediu **Native FPS (FG OFF)** separadamente de **Displayed FPS (FG ON)**, `CPU Busy` / `GPU Busy`, `p95` / `p99`, VRAM e Commit com `PresentMon` (`.refs/tools/presentmon/PresentMon-2.6.0-x64.exe`)?
