// The layer's use of D3D12 Memory Allocator (D3D12MemAlloc.h, D3D12MemAlloc.cpp: AMD's, v3.3.0, as
// released; LICENSE.txt, NOTICES.txt), as C functions for `larp_gpu::texheap`.
//
// A texture is placed in a piece of a heap of one of five pools of the allocator's:
// - [0] non-RT/DS textures larger than 4 MiB (or fallback when sub-pools are absent),
// - [1] RT/DS target textures,
// - [2] small textures placed on 4 KiB (<= 128 KiB, non-RT/DS),
// - [3] non-RT/DS textures <= 1 MiB,
// - [4] non-RT/DS textures <= 4 MiB.
//
// The pools have a fixed heap size. That is what keeps the allocator's own budget rule out: in its
// default pools, and in a pool that sizes its heaps itself, an allocation made while the process is
// over the system's budget gets a heap of its own before the heaps there are looked at
// (`CalcAllocationParams`, `AllocateMemory`), so their free space is never taken again and every
// texture is a heap. A pool with a fixed heap size has no such path. Whether a pool may make a heap
// is the caller's word (`grow`) and the waste-bound callback (`may_make`).
//
// The piece is the texture's private data, so it goes back to the allocator when the host destroys
// the texture, whoever held it last.
#include <atomic>

#include "D3D12MemAlloc.h"

// {5C2E8E1B-93F4-4B0C-A6D1-3E7F0B2A9C44}
static const GUID PIECE = { 0x5c2e8e1b, 0x93f4, 0x4b0c, { 0xa6, 0xd1, 0x3e, 0x7f, 0x0b, 0x2a, 0x9c, 0x44 } };

struct Heaps {
    D3D12MA::Allocator* allocator;
    // [0] non-RT/DS > 4 MiB, [1] targets, [2] 4 KiB small (non-RT/DS), [3] <= 1 MiB, [4] <= 4 MiB.
    D3D12MA::Pool* pools[5];
    UINT64 blocks[5];
    int (*bound)(UINT64 held, UINT64 live, UINT64 block);
    std::atomic<D3D12MA::Allocation*> ahead[5];
};

static const UINT64 MEDIUM_MOST = 1 << 20;
static const UINT64 LARGE_MOST = 4 << 20;

static D3D12_HEAP_FLAGS holds(int target) {
    return target ? D3D12_HEAP_FLAG_ALLOW_ONLY_RT_DS_TEXTURES : D3D12_HEAP_FLAG_ALLOW_ONLY_NON_RT_DS_TEXTURES;
}

// The allocator and its 5 pools of heaps sized by `blocks[0..5]`.
// `low`: bit 0 sets D3D12_RESIDENCY_PRIORITY_LOW on non-RT/DS pools; bit 1 sets
// D3D12_RESIDENCY_PRIORITY_HIGH on the RT/DS pool.
extern "C" HRESULT larp_d3d12ma_create(
    ID3D12Device* device,
    IDXGIAdapter* adapter,
    const UINT64* blocks,
    int low,
    int (*bound)(UINT64, UINT64, UINT64),
    Heaps** heaps
) {
    *heaps = nullptr;
    if (!blocks || !blocks[0] || !blocks[1] || !blocks[2]) {
        return E_INVALIDARG;
    }
    D3D12MA::ALLOCATOR_DESC desc = {};
    desc.pDevice = device;
    desc.pAdapter = adapter;
    // A heap is not zeroed at its making: a piece holds what the texture before it held anyway.
    desc.Flags = D3D12MA::ALLOCATOR_FLAG_DEFAULT_POOLS_NOT_ZEROED;
    Heaps* made = new Heaps();
    made->allocator = nullptr;
    for (int i = 0; i < 5; ++i) {
        made->pools[i] = nullptr;
        made->blocks[i] = blocks[i];
        made->ahead[i].store(nullptr);
    }
    made->bound = bound;
    HRESULT hr = D3D12MA::CreateAllocator(&desc, &made->allocator);
    for (int i = 0; SUCCEEDED(hr) && i < 5; ++i) {
        if (!blocks[i]) {
            continue;
        }
        D3D12MA::POOL_DESC pool = {};
        pool.HeapProperties.Type = D3D12_HEAP_TYPE_DEFAULT;
        pool.HeapFlags = holds(i == 1) | D3D12MA_RECOMMENDED_HEAP_FLAGS;
        pool.BlockSize = blocks[i];
        if ((low & 1) && i != 1) {
            pool.ResidencyPriority = D3D12_RESIDENCY_PRIORITY_LOW;
        }
        if ((low & 2) && i == 1) {
            pool.ResidencyPriority = D3D12_RESIDENCY_PRIORITY_HIGH;
        }
        hr = made->allocator->CreatePool(&pool, &made->pools[i]);
    }
    if (FAILED(hr)) {
        for (D3D12MA::Pool* pool : made->pools) {
            if (pool) {
                pool->Release();
            }
        }
        if (made->allocator) {
            made->allocator->Release();
        }
        delete made;
        return hr;
    }
    *heaps = made;
    return S_OK;
}

static int pool_of(const Heaps* heaps, int target, bool on_small, UINT64 size) {
    if (target) {
        return 1;
    }
    if (on_small) {
        return 2;
    }
    if (heaps->pools[3] && size <= MEDIUM_MOST) {
        return 3;
    }
    if (heaps->pools[4] && size <= LARGE_MOST) {
        return 4;
    }
    return 0;
}

static UINT64 ahead_bytes(Heaps* heaps, int at) {
    return heaps->ahead[at].load() ? heaps->blocks[at] : 0;
}

static bool may_make(Heaps* heaps, int at) {
    if (!heaps->bound || at < 2 || !heaps->pools[at]) {
        return true;
    }
    D3D12MA::Statistics s = {};
    heaps->pools[at]->GetStatistics(&s);
    const UINT64 ahead = ahead_bytes(heaps, at);
    const UINT64 live = (s.AllocationBytes > ahead) ? (s.AllocationBytes - ahead) : 0;
    return heaps->bound(s.BlockBytes, live, heaps->blocks[at]) != 0;
}

static bool take_ahead(Heaps* heaps, int at) {
    D3D12MA::Allocation* ahead = heaps->ahead[at].exchange(nullptr);
    if (!ahead) {
        return false;
    }
    ahead->Release();
    return true;
}

// What `desc` takes placed on 4 KiB is probed and cached on the Rust side (`texheap::AllocCache`).
static HRESULT place(
    Heaps* heaps,
    ID3D12Device* device,
    const D3D12_RESOURCE_DESC* desc,
    const D3D12_RESOURCE_ALLOCATION_INFO* info,
    bool on_small,
    D3D12_RESOURCE_STATES state,
    BOOL grow,
    ID3D12Resource** texture,
    UINT32* how
) {
    *texture = nullptr;
    *how = 0;
    const int target = (desc->Flags & (D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL)) != 0;
    D3D12MA::Allocation* piece = nullptr;
    HRESULT hr = E_OUTOFMEMORY;
    const int at = pool_of(heaps, target, on_small, info->SizeInBytes);
    bool own = info->SizeInBytes > heaps->blocks[at];
    UINT32 also = 0;
    if (!own) {
        D3D12MA::ALLOCATION_DESC in = {};
        in.CustomPool = heaps->pools[at];
        in.Flags = D3D12MA::ALLOCATION_FLAG_NEVER_ALLOCATE;
        hr = heaps->allocator->AllocateMemory(&in, info, &piece);
        if (FAILED(hr) && take_ahead(heaps, at)) {
            hr = heaps->allocator->AllocateMemory(&in, info, &piece);
            if (SUCCEEDED(hr)) {
                also |= 32;
            }
        }
        if (FAILED(hr) && grow != 2) {
            if (may_make(heaps, at)) {
                in.Flags = D3D12MA::ALLOCATION_FLAG_NONE;
                hr = heaps->allocator->AllocateMemory(&in, info, &piece);
                if (SUCCEEDED(hr)) {
                    also |= 16;
                }
                if (grow == 0) {
                    *how = 1;
                }
            } else if (on_small) {
                return E_OUTOFMEMORY;
            } else {
                own = true;
                *how = 8;
            }
        }
    }
    if (own) {
        if (grow == 2) {
            return E_OUTOFMEMORY;
        }
        D3D12MA::ALLOCATION_DESC mine = {};
        mine.HeapType = D3D12_HEAP_TYPE_DEFAULT;
        mine.ExtraHeapFlags = holds(target);
        mine.Flags = D3D12MA::ALLOCATION_FLAG_COMMITTED;
        hr = heaps->allocator->AllocateMemory(&mine, info, &piece);
        *how = (*how & 8) | 2;
    }
    if (FAILED(hr)) {
        return hr;
    }
    *how |= also | (static_cast<UINT32>(at) << 6);
    hr = device->CreatePlacedResource(piece->GetHeap(), piece->GetOffset(), desc, state, nullptr, IID_PPV_ARGS(texture));
    if (SUCCEEDED(hr)) {
        hr = (*texture)->SetPrivateDataInterface(PIECE, piece);
    }
    // The texture holds the piece now; where it does not, this gives the piece back.
    piece->Release();
    if (FAILED(hr) && *texture) {
        (*texture)->Release();
        *texture = nullptr;
    }
    return hr;
}

extern "C" HRESULT larp_d3d12ma_texture(
    Heaps* heaps,
    ID3D12Device* device,
    const D3D12_RESOURCE_DESC* asked,
    UINT64 whole_size,
    UINT64 whole_align,
    UINT64 small_size,
    UINT64 small_align,
    D3D12_RESOURCE_STATES state,
    BOOL grow,
    ID3D12Resource** texture,
    UINT64* bytes,
    UINT32* how,
    UINT64* saved
) {
    *texture = nullptr;
    *how = 0;
    *saved = 0;
    if (whole_size == UINT64_MAX) {
        return E_INVALIDARG;
    }
    D3D12_RESOURCE_DESC desc = *asked;
    const D3D12_RESOURCE_ALLOCATION_INFO whole = { whole_size, whole_align };
    if (small_size != 0) {
        desc.Alignment = D3D12_SMALL_RESOURCE_PLACEMENT_ALIGNMENT;
        const D3D12_RESOURCE_ALLOCATION_INFO info = { small_size, small_align };
        *bytes = info.SizeInBytes;
        if (SUCCEEDED(place(heaps, device, &desc, &info, true, state, grow, texture, how))) {
            *how += 4;
            *saved = whole.SizeInBytes - info.SizeInBytes;
            return S_OK;
        }
        desc.Alignment = 0;
    }
    *bytes = whole.SizeInBytes;
    return place(heaps, device, &desc, &whole, false, state, grow, texture, how);
}

// The bytes of the allocator's heaps of the card's own memory, and those of them in pieces taken
// (excluding pre-allocated `ahead` blocks).
extern "C" void larp_d3d12ma_bytes(Heaps* heaps, UINT64* all, UINT64* taken) {
    D3D12MA::Budget own = {};
    heaps->allocator->GetBudget(&own, nullptr);
    *all = own.Stats.BlockBytes;
    UINT64 ahead = 0;
    for (int i = 0; i < 5; ++i) {
        ahead += ahead_bytes(heaps, i);
    }
    *taken = (own.Stats.AllocationBytes > ahead) ? (own.Stats.AllocationBytes - ahead) : 0;
}

// The pools' heaps: their count and bytes, and how many of them are empty and kept.
extern "C" void larp_d3d12ma_blocks(Heaps* heaps, UINT64* count, UINT64* bytes, UINT64* spare) {
    *count = 0;
    *bytes = 0;
    *spare = 0;
    for (D3D12MA::Pool* pool : heaps->pools) {
        if (!pool) {
            continue;
        }
        D3D12MA::Statistics s = {};
        pool->GetStatistics(&s);
        *count += s.BlockCount;
        *bytes += s.BlockBytes;
        *spare += pool->GetEmptyBlockCount();
    }
}

// Total bytes in empty pool heaps and pre-allocated `ahead` blocks across all 5 pools.
extern "C" UINT64 larp_d3d12ma_spare_bytes(Heaps* heaps) {
    if (!heaps) {
        return 0;
    }
    UINT64 total = 0;
    for (int i = 0; i < 5; ++i) {
        D3D12MA::Pool* pool = heaps->pools[i];
        if (pool) {
            total += static_cast<UINT64>(pool->GetEmptyBlockCount()) * heaps->blocks[i];
        }
        total += ahead_bytes(heaps, i);
    }
    return total;
}

// How many empty heaps each pool keeps instead of giving them back to the driver.
extern "C" BOOL larp_d3d12ma_spares(Heaps* heaps, UINT64 count, UINT64 max_release) {
    bool has_more = false;
    UINT64 remaining = max_release;
    for (D3D12MA::Pool* pool : heaps->pools) {
        if (!pool) {
            continue;
        }
        size_t released = 0;
        if (pool->SetSpareBlocks(static_cast<size_t>(count), static_cast<size_t>(remaining), &released)) {
            has_more = true;
        }
        remaining = (released < remaining) ? (remaining - released) : 0;
    }
    return has_more ? 1 : 0;
}

extern "C" void larp_d3d12ma_pool(
    Heaps* heaps,
    int at,
    UINT64* block,
    UINT64* held,
    UINT64* taken,
    int* ahead
) {
    *block = 0;
    *held = 0;
    *taken = 0;
    *ahead = 0;
    if (!heaps || at < 0 || at >= 5 || !heaps->pools[at]) {
        return;
    }
    D3D12MA::Statistics s = {};
    heaps->pools[at]->GetStatistics(&s);
    const UINT64 mine = ahead_bytes(heaps, at);
    *block = heaps->blocks[at];
    *held = s.BlockBytes;
    *taken = (s.AllocationBytes > mine) ? (s.AllocationBytes - mine) : 0;
    *ahead = mine != 0;
}

extern "C" HRESULT larp_d3d12ma_make_ahead(Heaps* heaps, int at, int* made) {
    *made = 0;
    if (!heaps || at < 0 || at >= 5 || !heaps->pools[at]) {
        return E_INVALIDARG;
    }
    if (heaps->ahead[at].load()) {
        return S_FALSE;
    }
    if (!may_make(heaps, at)) {
        return E_OUTOFMEMORY;
    }
    D3D12MA::Statistics before = {};
    heaps->pools[at]->GetStatistics(&before);
    D3D12MA::ALLOCATION_DESC in = {};
    in.CustomPool = heaps->pools[at];
    D3D12_RESOURCE_ALLOCATION_INFO whole = {};
    whole.SizeInBytes = heaps->blocks[at];
    whole.Alignment = D3D12_DEFAULT_RESOURCE_PLACEMENT_ALIGNMENT;
    D3D12MA::Allocation* piece = nullptr;
    const HRESULT hr = heaps->allocator->AllocateMemory(&in, &whole, &piece);
    if (FAILED(hr)) {
        return hr;
    }
    D3D12MA::Statistics after = {};
    heaps->pools[at]->GetStatistics(&after);
    *made = after.BlockCount > before.BlockCount;
    D3D12MA::Allocation* none = nullptr;
    if (!heaps->ahead[at].compare_exchange_strong(none, piece)) {
        piece->Release();
        return S_FALSE;
    }
    return S_OK;
}

extern "C" int larp_d3d12ma_drop_ahead(Heaps* heaps, int at) {
    if (!heaps || at < 0 || at >= 5) {
        return 0;
    }
    D3D12MA::Allocation* ahead = heaps->ahead[at].exchange(nullptr);
    if (!ahead) {
        return 0;
    }
    ahead->Release();
    return 1;
}

// Per-pool D3D12MA telemetry: `[capacity, holes, spare]` in bytes for up to `pool_count` pools
// (matching `Heaps::pools` 5-pool layout).
// Uses `CalculateStatistics`; callers must keep invocations periodic/throttled (never every frame).
extern "C" void larp_d3d12ma_pool_stats(
    Heaps* heaps,
    UINT32 pool_count,
    UINT64* capacity,
    UINT64* holes,
    UINT64* spare
) {
    if (!capacity || !holes || !spare) {
        return;
    }
    for (UINT32 i = 0; i < pool_count; ++i) {
        capacity[i] = 0;
        holes[i] = 0;
        spare[i] = 0;
    }
    if (!heaps) {
        return;
    }
    constexpr UINT32 kPools = static_cast<UINT32>(sizeof(heaps->pools) / sizeof(heaps->pools[0]));
    const UINT32 count = (pool_count < kPools) ? pool_count : kPools;
    for (UINT32 i = 0; i < count; ++i) {
        D3D12MA::Pool* pool = heaps->pools[i];
        if (!pool) {
            continue;
        }
        D3D12MA::DetailedStatistics ds = {};
        pool->CalculateStatistics(&ds);
        const UINT64 block_bytes = ds.Stats.BlockBytes;
        const UINT64 mine = ahead_bytes(heaps, static_cast<int>(i));
        const UINT64 alloc_bytes = (ds.Stats.AllocationBytes > mine) ? (ds.Stats.AllocationBytes - mine) : 0;
        const UINT64 empty_blocks = pool->GetEmptyBlockCount();
        const UINT64 block_size = pool->GetDesc().BlockSize;
        UINT64 spare_bytes = empty_blocks * block_size + mine;
        const UINT64 free_bytes = (block_bytes > alloc_bytes) ? (block_bytes - alloc_bytes) : 0;
        if (spare_bytes > free_bytes) {
            spare_bytes = free_bytes;
        }
        capacity[i] = block_bytes;
        holes[i] = free_bytes - spare_bytes;
        spare[i] = spare_bytes;
    }
}
