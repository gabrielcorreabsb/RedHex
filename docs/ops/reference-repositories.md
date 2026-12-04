# RedHex — Repositórios e Links de Referência para Análise do Agente

Este documento lista os repositórios externos de **RHI, BCPack em GPU e camadas de tradução Xbox Series (D3D12.X)**, com foco no que o agente deve auditar e cruzar com o `dev` local (alvo: **RX 9070 XT 16 GB / RDNA 4 + 9800X3D + 32 GB RAM · RT off**).

> **Regra Clean-Room:** Use estes repositórios exclusivamente para estudo arquitetural, comparação de implementações open-source e portabilidade de correções *clean-room*. Nunca copie assets proprietários, dumps ou vetores derivados de binários de jogos para o repositório.

---

## 1. BCPack na GPU (Prioridade Alta — Offloading de CPU para RDNA 4)

Substituir ou acelerar `crates/redhex-formats/src/bcpack.rs` na CPU usando Compute Shaders na fila de Async Compute integrada ao `crates/redhex-hle/src/modules/dstorage.rs`.

| Repositório | Link | O que o Agente deve analisar |
| :--- | :--- | :--- |
| **POMXARK/bcpack-gpu-hlsl** | https://github.com/POMXARK/bcpack-gpu-hlsl | Shaders HLSL *clean-room* para decodificação de BCPack direto na GPU e parâmetros de entropia rANS (16 lanes para BC7). Verificar compatibilidade com Wave32 / GFX12 via `rga.exe`. |
| **POMXARK/bcpack-gpu-sdk** | https://github.com/POMXARK/bcpack-gpu-sdk | Arquitetura da interface C-ABI (`BcPackDecodeToTexture2D` e `BcPackDecodeBatch`), suporte aos 6 formatos (`BC1/BC3/BC4/BC5/BC6H/BC7`) e testes de paridade bit-a-bit contra `bcpack-rs`. |
| **Ahmet-Dedeler/bcpack-rs** | https://github.com/Ahmet-Dedeler/bcpack-rs | Especificação técnica (`docs/BCPACK_SPEC.md`) do codec rANS da MDU do Xbox Series X\|S para validação de bordas e modos BC7. |

---

## 2. Upstream & Forks de Referência (Compatibilidade Xbox Series / D3D12.X)

Repos para comparação arquitetural, auditoria de RHI e triagem de patches de CPU/VRAM/shaders.

| Repositório | Link | O que o Agente deve analisar |
| :--- | :--- | :--- |
| **eikkapine/jaxe** *(Upstream base)* | https://github.com/eikkapine/jaxe | Desde 2026-12-03 publicado como dois snapshots de um commit só: `main` (NVIDIA) e `amd` (AMD, o nosso alvo; `upstream/amd`). Conferir commits recentes de reuso de memória de upload, eviction em placas de 16 GB e frame pacing antes de portar patches externos duplicados. |
| **tyr0nsur/Darner** | https://github.com/tyr0nsur/Darner (antes em codeberg.org/TrustNo1-Coder/Darner, arquivado) | Auditar patches de DirectStorage, detiling, gerenciamento de upload/readback e otimizações de CPU (descartar o que for específico de NVIDIA/DLSS ou que conflite com `LOW_HOLD` / `REDHEX_PIPELINE_WAIT_MS=16`). |
| **readmet3xt-lab/foxhound** | https://github.com/readmet3xt-lab/foxhound | Referência de batching de submissão, async submit e reserva de memória; adaptar sempre para AMD RDNA4 e validar com replay. |
| **SandBar-developer/VIctory-SandBar** | https://github.com/SandBar-developer/VIctory-SandBar | Remote `sandbar`: pool de texturas (`POOL_SMALL`), conjunto coerente do pool, reservas no `xmem`; medições deles são de RTX 3080. |
| **lobomfz/VIctory-xmem** | https://github.com/lobomfz/VIctory-xmem | Sem remote: foco em Linux/vkd3d e modo de benchmark; só consulta. |
| **xcl-dev/xcl** | https://github.com/xcl-dev/xcl | Camada de compatibilidade Xbox Series independente; útil como referência cruzada para comportamento de runtime, `XMem` e chamadas de sistema. |
| **ZigZagBoi1/ScarlettPort** | https://github.com/ZigZagBoi1/ScarlettPort | Referência de controle de render scale e watchdog/TDR. |

---

## 3. Documentação Oficial de Plataforma e Hardware (Microsoft & AMD)

Fontes canônicas (já clonadas/baixadas em `.refs/` via `scripts/setup-refs.ps1`) para validar APIs antes de escrever código Rust/HLSL.

* **Microsoft DirectX-Specs:** https://github.com/microsoft/DirectX-Specs
* **Microsoft GDK (Público):** https://github.com/microsoft/GDK
* **Microsoft `windows-rs` (Bindings D3D12/DXGI):** https://github.com/microsoft/windows-rs
* **DirectX Shader Compiler (DXC):** https://github.com/microsoft/DirectXShaderCompiler
* **AMD FidelityFX SDK (FSR 4 / FG):** https://github.com/GPUOpen-Effects/FidelityFX-SDK
* **AMD GPUOpen Manuals (RDNA Performance Guide & GFX12 ISA):** https://gpuopen.com/manuals/
* **AMD Radeon Developer Tool Suite (`rga`, `rgd`, `rgp`):** https://gpuopen.com/tools/
* **PresentMon CLI:** https://github.com/GameTechDev/PresentMon

---

## 4. Roteiro Sugerido de Auditoria para o Agente

Ao analisar os repositórios acima, siga esta ordem para evitar retrabalho:

1. **Sincronização de Baseline:** Conferir `upstream/main` (`eikkapine/jaxe`) e `darner/main` com `git show` contra a branch `dev` local para não reimplementar fixes já presentes no código.
2. **Estudo de BCPack na GPU:** Clonar `POMXARK/bcpack-gpu-hlsl` e `POMXARK/bcpack-gpu-sdk` em `.refs/` e avaliar a viabilidade de integração como compute pass opt-in via flag `REDHEX_...=0|1` atrás da fila de `dstorage.rs`.
3. **Alinhamento com a Fase 4 ([ROADMAP.md](../../ROADMAP.md)):** Cruzar as notas da camada RHI (`redhex-rhi`) com a possibilidade de usar `D3D12_HEAP_TYPE_GPU_UPLOAD` (via Agility SDK) no Constant Ring de 8 MiB na RX 9070 XT.
4. **Validação Obrigatória:** Qualquer port derivado destes repositórios deve respeitar o *Definition of Done* do [ROADMAP.md](../../ROADMAP.md) (`cargo xtask policy`, testes direcionados, replay sem divergência de pixels e benchmark A/B com **Native FPS FG OFF** separado de **FG ON**).
