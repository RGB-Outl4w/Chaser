use super::{PACK, Plan, USER_WORDS};
use crate::pipeline::host::Stage;
use windows::Win32::Graphics::Direct3D12::*;

pub(super) fn create(
    device: &ID3D12Device,
    bytes: &[u8],
    plan: Option<&Plan>,
    samplers: &[D3D12_STATIC_SAMPLER_DESC],
) -> windows::core::Result<(ID3D12RootSignature, ID3D12PipelineState)> {
    let mut params = vec![D3D12_ROOT_PARAMETER1 {
        ParameterType: D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
        Anonymous: D3D12_ROOT_PARAMETER1_0 {
            Constants: D3D12_ROOT_CONSTANTS {
                ShaderRegister: 0,
                RegisterSpace: 0,
                Num32BitValues: USER_WORDS,
            },
        },
        ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
    }];
    let mut root = |kind, reg| {
        params.push(D3D12_ROOT_PARAMETER1 {
            ParameterType: kind,
            Anonymous: D3D12_ROOT_PARAMETER1_0 {
                Descriptor: D3D12_ROOT_DESCRIPTOR1 {
                    ShaderRegister: reg,
                    RegisterSpace: 1,
                    Flags: D3D12_ROOT_DESCRIPTOR_FLAG_DATA_VOLATILE,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        })
    };
    let mut ranges = Vec::new();
    let mut table = |kind, space, reg| {
        ranges.push(D3D12_DESCRIPTOR_RANGE1 {
            RangeType: kind,
            NumDescriptors: 1,
            BaseShaderRegister: reg,
            RegisterSpace: space,
            Flags: if space == 1 {
                D3D12_DESCRIPTOR_RANGE_FLAG_DATA_STATIC_WHILE_SET_AT_EXECUTE
            } else {
                D3D12_DESCRIPTOR_RANGE_FLAG_DATA_VOLATILE
            },
            OffsetInDescriptorsFromTableStart: 0,
        })
    };
    if let Some(p) = plan {
        for b in &p.cbvs {
            root(D3D12_ROOT_PARAMETER_TYPE_CBV, b[0]);
        }
        for t in &p.srvs {
            root(D3D12_ROOT_PARAMETER_TYPE_SRV, t[0]);
        }
        for t in &p.tables {
            table(D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 2, t[0]);
        }
        for u in &p.uavs {
            table(D3D12_DESCRIPTOR_RANGE_TYPE_UAV, 2, u[0]);
        }
    } else {
        root(D3D12_ROOT_PARAMETER_TYPE_SRV, 253);
        table(D3D12_DESCRIPTOR_RANGE_TYPE_SRV, 1, 252);
    }
    // Finalize ranges before taking any pointers. They live through root serialization.
    for range in &ranges {
        params.push(D3D12_ROOT_PARAMETER1 {
            ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
            Anonymous: D3D12_ROOT_PARAMETER1_0 {
                DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE1 {
                    NumDescriptorRanges: 1,
                    pDescriptorRanges: range,
                },
            },
            ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
        });
    }
    let signature = crate::pipeline::host::companion_root(device, &params, samplers)?;
    let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
        pRootSignature: std::mem::ManuallyDrop::new(Some(signature.clone())),
        CS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: bytes.as_ptr().cast(),
            BytecodeLength: bytes.len(),
        },
        ..Default::default()
    };
    // SAFETY: the signature and DXIL remain live through synchronous pipeline creation.
    let result: windows::core::Result<ID3D12PipelineState> =
        unsafe { device.CreateComputePipelineState(&desc) };
    drop(std::mem::ManuallyDrop::into_inner(desc.pRootSignature));
    Ok((signature, result?))
}

const BASE: &str = "0df1161bc0836b8fed1dd0c2643d4bfc002acded304201b82dc4fb188942909f";
const DIRECT: &str = "52f8b5e4a03bd6d8e357169697e006f6b60c4f17e18f6eb9ae00c238adc6e627";
pub(crate) struct Companion {
    pub(crate) root: ID3D12RootSignature,
    pub(crate) pso: ID3D12PipelineState,
    pub(crate) plan: Plan,
    pub(crate) apply: bool,
}

impl Companion {
    pub(crate) fn new(
        device: &ID3D12Device,
        stages: &[Stage],
        samplers: &[D3D12_STATIC_SAMPLER_DESC],
        group: Option<(u32, u32)>,
    ) -> Option<Box<Self>> {
        let [stage] = stages else { return None };
        if stage.shader.hash != "34fb51b8a0312e82" || stage.shader.stage != "compute" {
            return None;
        }
        let apply = match std::env::var("CHASER_TEMPORAL_GI").as_deref() {
            Ok("on") => true,
            Ok("probe") => false,
            _ => return None,
        };
        let make = || -> Result<Self, String> {
            let contract = &PACK[1];
            if group.is_some()
                || !matches!(stage.user_data, Some((_, 8)))
                || samplers.len() != 2
                || !stage.translated().replaced
                || !super::eligible(true, true, "compute", contract.hash)
                || contract.hash != stage.shader.hash
            {
                return Err("unexpected temporal interface".into());
            }
            let base = stage
                .shader
                .dxil_bytes(false, false)
                .ok_or("missing ordinary shader")?;
            if blake3::hash(&base).to_hex().as_str() != BASE {
                return Err("custom ordinary shader".into());
            }
            let dir =
                std::env::var_os("CHASER_TEMPORAL_PACK").ok_or("missing CHASER_TEMPORAL_PACK")?;
            let (file, plan) = contract.load(std::path::Path::new(&dir))?;
            if blake3::hash(&file.bytes).to_hex().as_str() != DIRECT
                || (
                    plan.cbvs.len(),
                    plan.srvs.len(),
                    plan.tables.len(),
                    plan.uavs.len(),
                ) != (4, 3, 20, 11)
            {
                return Err("unrecognized temporal pack".into());
            }
            // Deliberately outside the ordinary manifest, shader and PSO caches.
            let (root, pso) =
                create(device, &file.bytes, Some(&plan), samplers).map_err(|e| e.to_string())?;
            Ok(Self {
                root,
                pso,
                plan,
                apply,
            })
        };
        match make() {
            Ok(c) => {
                tracing::info!(apply, dxil = DIRECT, "Chaser temporal GI ready");
                Some(Box::new(c))
            }
            Err(error) => {
                tracing::warn!(%error,"Chaser temporal GI kept ordinary shader");
                None
            }
        }
    }
}
