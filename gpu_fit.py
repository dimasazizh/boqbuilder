"""Short-lived OpenCL worker. A device/driver failure cannot kill the trainer."""
import ctypes as c
import sys
import os
import numpy as np

P, I, U, S, B = c.c_void_p, c.c_int, c.c_uint, c.c_size_t, c.c_uint64

SOURCE = b"""
__kernel void fit(__global const float *images, __global const int *offset,
                  __global float *centroids, int width) {
    int id = get_global_id(0), group = id / width, pixel = id % width;
    float sum = 0;
    for (int i = offset[group]; i < offset[group+1]; i++)
        sum += images[i * width + pixel];
    centroids[id] = sum / (offset[group+1] - offset[group]);
}
"""


def fit(folder):
    from pathlib import Path
    root = Path(folder)
    data = np.load(root/'samples.npy', allow_pickle=False)
    offsets = np.load(root/'offsets.npy', allow_pickle=False)
    if (data.dtype != np.float32 or data.ndim != 2 or offsets.dtype != np.int32 or
            offsets.ndim != 1 or len(offsets)<2 or offsets[0]!=0 or offsets[-1]!=len(data)
            or np.any(np.diff(offsets)<=0) or data.size>=2**31):
        raise ValueError('Invalid training arrays')
    data = np.ascontiguousarray(data)
    offsets = np.ascontiguousarray(offsets)
    result = np.empty((len(offsets)-1,data.shape[1]),np.float32)
    if sys.platform=='win32':
        lib = c.WinDLL('OpenCL.dll',winmode=0x800)
    elif sys.platform=='darwin':
        lib = c.CDLL('/System/Library/Frameworks/OpenCL.framework/OpenCL')
    else:
        raise RuntimeError('Unsupported platform')

    def call(name, types, *args, handle=False):
        fn = getattr(lib,'cl'+name)
        fn.argtypes = types
        fn.restype = P if handle else I
        value = fn(*args)
        if (not value if handle else value!=0):
            raise RuntimeError(f'OpenCL {name} failed' if handle else f'OpenCL {name} returned {value}')
        return value

    platforms = (P*32)()
    count = U()
    call('GetPlatformIDs',[U,P,P],32,platforms,c.byref(count))
    gpu = P()
    for platform in platforms[:count.value]:
        try:
            call('GetDeviceIDs',[P,B,U,P,P],platform,4,1,c.byref(gpu),None)
            break
        except RuntimeError:
            continue
    else:
        raise RuntimeError('No GPU')
    name = c.create_string_buffer(1024)
    call('GetDeviceInfo',[P,U,S,P,P],gpu,0x102b,len(name),name,None)
    ctx = call('CreateContext',[P,U,P,P,P,P],None,1,c.byref(gpu),None,None,None,handle=True)
    queue = call('CreateCommandQueue',[P,P,B,P],ctx,gpu,0,None,handle=True)
    src = c.c_char_p(SOURCE)
    prog = call('CreateProgramWithSource',[P,U,P,P,P],ctx,1,c.byref(src),None,None,handle=True)
    call('BuildProgram',[P,U,P,P,P,P],prog,0,None,None,None,None)
    kernel = call('CreateKernel',[P,c.c_char_p,P],prog,b'fit',None,handle=True)
    buffers = []
    for i,arr in enumerate((data,offsets,result)):
        buf = P(call('CreateBuffer',[P,B,S,P,P],ctx,36 if i<2 else 2,
                     arr.nbytes,arr.ctypes.data if i<2 else None,None,handle=True))
        buffers.append(buf)
        call('SetKernelArg',[P,U,S,P],kernel,i,c.sizeof(P),c.byref(buf))
    call('SetKernelArg',[P,U,S,P],kernel,3,c.sizeof(I),c.byref(I(data.shape[1])))
    call('EnqueueNDRangeKernel',[P,P,U,P,P,P,U,P,P],queue,kernel,1,None,c.byref(S(result.size)),None,0,None,None)
    label = name.value.decode('utf8','replace')+f' · PID {os.getpid()}'
    print('DEVICE|Model fitting · GPU submitted · '+label,flush=True)
    call('EnqueueReadBuffer',[P,P,U,S,S,P,U,P,P],queue,buffers[-1],1,0,result.nbytes,result.ctypes.data,0,None,None)
    np.save(root/'centroids.npy',result)
    print('DEVICE|Model fitting · GPU computation completed · '+label,flush=True)
