//! Read independent marker triples through both leading RGB32 alias lines.
use super::{GRID12_SLACK, alias_range};
use crate::{gpu_tests, host, poolheap};
use std::mem::ManuallyDrop;
use windows::Win32::Graphics::Direct3D12::*;
use windows::Win32::Graphics::Dxgi::Common::DXGI_FORMAT_R32G32B32_UINT;
use windows::core::{Interface, Result, s};

#[test]
#[ignore = "requires an NVIDIA D3D12 adapter"]
fn two_rgb32_aliases_read_the_original_triples() -> Result<()> {
    if !gpu_tests::isolated() {
        return Ok(());
    }
    let device = gpu_tests::nvidia_device()?;
    let size = 65536;
    let range = D3D12_DESCRIPTOR_RANGE {
        RangeType: D3D12_DESCRIPTOR_RANGE_TYPE_SRV,
        NumDescriptors: 2,
        ..Default::default()
    };
    let table = D3D12_ROOT_PARAMETER {
        ParameterType: D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE,
        Anonymous: D3D12_ROOT_PARAMETER_0 {
            DescriptorTable: D3D12_ROOT_DESCRIPTOR_TABLE {
                NumDescriptorRanges: 1,
                pDescriptorRanges: &range,
            },
        },
        ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
    };
    let root = host::root_signature_from_params(
        &device,
        &[
            table,
            host::root_param_descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, 0),
        ],
    )?;
    let code = host::compile(
        "Buffer<uint3> a:register(t0); Buffer<uint3> b:register(t1); RWByteAddressBuffer dst:register(u0);
         [numthreads(1,1,1)] void main() { dst.Store3(0,a[0]); dst.Store3(12,b[0]); }",
        s!("main"), s!("cs_5_1")).expect("grid probe shader");
    let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
        pRootSignature: ManuallyDrop::new(Some(root.clone())),
        CS: D3D12_SHADER_BYTECODE {
            pShaderBytecode: code.as_ptr().cast(),
            BytecodeLength: code.len(),
        },
        ..Default::default()
    };
    // SAFETY: shader bytecode and root signature outlive creation.
    let pipeline: Result<ID3D12PipelineState> = unsafe { device.CreateComputePipelineState(&desc) };
    drop(ManuallyDrop::into_inner(desc.pRootSignature));
    let pipeline = pipeline?;
    // SAFETY: resources, descriptors and list storage remain live until the
    // queue signals completion. All mappings cover the exact copied bytes.
    unsafe {
        let props = |kind| D3D12_HEAP_PROPERTIES {
            Type: kind,
            ..Default::default()
        };
        let mut heap = None;
        device.CreateHeap(
            &D3D12_HEAP_DESC {
                SizeInBytes: GRID12_SLACK + size,
                Properties: props(D3D12_HEAP_TYPE_DEFAULT),
                Flags: D3D12_HEAP_FLAG_ALLOW_ONLY_BUFFERS,
                ..Default::default()
            },
            &mut heap,
        )?;
        let heap: ID3D12Heap = heap.unwrap();
        let placed = |from, width| -> Result<ID3D12Resource> {
            let mut r = None;
            device.CreatePlacedResource(
                &heap,
                from,
                &D3D12_RESOURCE_DESC {
                    Flags: D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
                    ..poolheap::buffer_desc(width)
                },
                D3D12_RESOURCE_STATE_COMMON,
                None,
                &mut r,
            )?;
            Ok(r.unwrap())
        };
        let base = placed(GRID12_SLACK, size)?;
        let buffer = |kind, state, flags| -> Result<ID3D12Resource> {
            let mut r = None;
            device.CreateCommittedResource(
                &props(kind),
                D3D12_HEAP_FLAG_NONE,
                &D3D12_RESOURCE_DESC {
                    Flags: flags,
                    ..poolheap::buffer_desc(64)
                },
                state,
                None,
                &mut r,
            )?;
            Ok(r.unwrap())
        };
        let upload = buffer(
            D3D12_HEAP_TYPE_UPLOAD,
            D3D12_RESOURCE_STATE_GENERIC_READ,
            D3D12_RESOURCE_FLAG_NONE,
        )?;
        let output = buffer(
            D3D12_HEAP_TYPE_DEFAULT,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
            D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS,
        )?;
        let read = buffer(
            D3D12_HEAP_TYPE_READBACK,
            D3D12_RESOURCE_STATE_COPY_DEST,
            D3D12_RESOURCE_FLAG_NONE,
        )?;
        let words = [0xdeadbeef_u32, 11, 12, 13, 0xdeadbeef, 21, 22, 23];
        let mut ptr = std::ptr::null_mut();
        upload.Map(0, None, Some(&mut ptr))?;
        assert!(!ptr.is_null());
        std::ptr::copy_nonoverlapping(words.as_ptr(), ptr.cast(), words.len());
        upload.Unmap(0, None);
        let ty = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
        let views: ID3D12DescriptorHeap =
            device.CreateDescriptorHeap(&D3D12_DESCRIPTOR_HEAP_DESC {
                Type: ty,
                NumDescriptors: 2,
                Flags: D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE,
                ..Default::default()
            })?;
        let mut aliases = Vec::new();
        for (i, offset) in [4, 20].into_iter().enumerate() {
            let (from, relative, width) = alias_range(GRID12_SLACK, size, offset, 12).unwrap();
            let alias = placed(from, width)?;
            assert_eq!(
                alias.GetGPUVirtualAddress() + relative,
                base.GetGPUVirtualAddress() + offset
            );
            let mut handle = views.GetCPUDescriptorHandleForHeapStart();
            handle.ptr += i * device.GetDescriptorHandleIncrementSize(ty) as usize;
            device.CreateShaderResourceView(
                &alias,
                Some(&D3D12_SHADER_RESOURCE_VIEW_DESC {
                    Format: DXGI_FORMAT_R32G32B32_UINT,
                    ViewDimension: D3D12_SRV_DIMENSION_BUFFER,
                    Shader4ComponentMapping: D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING,
                    Anonymous: D3D12_SHADER_RESOURCE_VIEW_DESC_0 {
                        Buffer: D3D12_BUFFER_SRV {
                            FirstElement: relative / 12,
                            NumElements: 1,
                            ..Default::default()
                        },
                    },
                }),
                handle,
            );
            aliases.push(alias);
        }
        let kind = D3D12_COMMAND_LIST_TYPE_DIRECT;
        let queue: ID3D12CommandQueue = device.CreateCommandQueue(&D3D12_COMMAND_QUEUE_DESC {
            Type: kind,
            ..Default::default()
        })?;
        let allocator: ID3D12CommandAllocator = device.CreateCommandAllocator(kind)?;
        let list: ID3D12GraphicsCommandList =
            device.CreateCommandList(0, kind, &allocator, &pipeline)?;
        let fence: ID3D12Fence = device.CreateFence(0, D3D12_FENCE_FLAG_NONE)?;
        list.CopyBufferRegion(&base, 0, &upload, 0, 32);
        list.ResourceBarrier(&[D3D12_RESOURCE_BARRIER {
            Type: D3D12_RESOURCE_BARRIER_TYPE_ALIASING,
            Anonymous: D3D12_RESOURCE_BARRIER_0 {
                Aliasing: ManuallyDrop::new(Default::default()),
            },
            ..Default::default()
        }]);
        list.SetComputeRootSignature(&root);
        list.SetDescriptorHeaps(&[Some(views.clone())]);
        list.SetComputeRootDescriptorTable(0, views.GetGPUDescriptorHandleForHeapStart());
        list.SetComputeRootUnorderedAccessView(1, output.GetGPUVirtualAddress());
        list.Dispatch(1, 1, 1);
        list.ResourceBarrier(&[host::transition(
            &output,
            D3D12_RESOURCE_STATE_UNORDERED_ACCESS,
            D3D12_RESOURCE_STATE_COPY_SOURCE,
        )]);
        list.CopyBufferRegion(&read, 0, &output, 0, 24);
        list.Close()?;
        queue.ExecuteCommandLists(&[Some(list.cast()?)]);
        queue.Signal(&fence, 1)?;
        fence.SetEventOnCompletion(1, Default::default())?;
        assert_eq!(fence.GetCompletedValue(), 1);
        let mut data = std::ptr::null_mut();
        read.Map(0, None, Some(&mut data))?;
        assert!(!data.is_null());
        let actual = data.cast::<[u32; 6]>().read_unaligned();
        read.Unmap(0, Some(&D3D12_RANGE::default()));
        assert_eq!(actual, [11, 12, 13, 21, 22, 23]);
    }
    Ok(())
}
