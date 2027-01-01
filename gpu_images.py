"""Isolate the system OpenCL driver from the PDF worker. One upload per sheet."""
import base64
import json
import os
from pathlib import Path
import subprocess
import sys
import threading

import cv2
import numpy as np


def peaks(scores, shape, threshold):
    """Keep only local maxima. Download a byte mask before reading any scores."""
    h,w = shape
    kernel = np.ones((max(3,h//2),max(3,w//2)),np.uint8)
    if isinstance(scores,np.ndarray):
        mask = scores>=threshold
        if not mask.any():
            return []
        mask &= scores==cv2.dilate(scores,kernel)
    else:
        mask = cv2.compare(scores, float(threshold), cv2.CMP_GE)
        if not cv2.countNonZero(mask):
            return []
        maxima = cv2.dilate(scores,kernel)
        mask = cv2.bitwise_and(mask,cv2.compare(scores,maxima,cv2.CMP_EQ)).get()
        scores = scores.get()
    ys,xs = np.nonzero(mask)
    return [(int(xs[k]),int(ys[k]),float(scores[ys[k],xs[k]]))
            for k in np.argsort(scores[ys,xs])[-2000:]]


def failure_reason(error):
    if isinstance(error,subprocess.TimeoutExpired):
        return f'GPU worker timed out after {error.timeout} seconds'
    if isinstance(error,subprocess.CalledProcessError):
        detail = error.stderr or ''
        if detail.strip():
            return detail.strip().splitlines()[-1][:400]
        return f'GPU worker exited with code {error.returncode}'
    return ' '.join(str(error).split())[:400] or type(error).__name__


def worker():
    try:
        _serve()
    except Exception as error:
        print(json.dumps({'error':failure_reason(error)}),flush=True)


def _serve():
    if not cv2.ocl.haveOpenCL():
        raise RuntimeError('OpenCV could not find an OpenCL runtime')
    cv2.ocl.setUseOpenCL(True)
    if not cv2.ocl.useOpenCL():
        raise RuntimeError('OpenCV could not activate an OpenCL GPU context')
    get_device = getattr(cv2.ocl,'Device_getDefault',None)
    device = get_device() if get_device else cv2.ocl.Device.getDefault()
    if not (device.type() & 4) or not device.available():  # CL_DEVICE_TYPE_GPU
        raise RuntimeError('OpenCL did not provide an available GPU')
    print(json.dumps([device.name(),'ready']),flush=True)
    stream = sys.stdin.buffer
    while header := stream.readline():
        op,shape,args = json.loads(header)
        if shape:
            data = np.frombuffer(stream.read(int(np.prod(shape))),np.uint8).reshape(shape)
            image = cv2.UMat(data)
        if op == 'sheet':
            sheet = image
            del data
            result = None
        elif op == 'patches':
            result = []
            for x,y,w,h in args:
                crop = cv2.UMat(sheet,(x,y,w,h))
                _,std = cv2.meanStdDev(crop)
                if isinstance(std,cv2.UMat):
                    std = std.get()
                if std.flat[0]<6:
                    result.append(None)
                    continue
                patch = cv2.resize(crop,(48,48),interpolation=cv2.INTER_AREA)
                result.append(base64.b64encode(patch.get().tobytes()).decode())
            del crop
        elif op == 'match':
            scores = cv2.matchTemplate(sheet,image,cv2.TM_CCOEFF_NORMED)
            result = peaks(scores,shape,args)
            del scores
        else:
            raise ValueError(op)
        cv2.ocl.finish()
        if not cv2.ocl.useOpenCL():
            raise RuntimeError('OpenCV disabled OpenCL during processing')
        print(json.dumps([device.name(),result],allow_nan=False),flush=True)


class Images:
    def __init__(self,report):
        self.report = report
        self.process = None
        self.failed = False

    def close(self):
        if self.process is not None:
            proc,self.process = self.process,None
            proc.kill()
            proc.wait()
            try:
                proc.stdin.close()
            except BrokenPipeError:
                pass
            proc.stdout.close()

    @staticmethod
    def response(proc):
        raw = proc.stdout.readline()
        if not raw:
            raise RuntimeError(f'GPU worker exited with code {proc.wait(timeout=2)}')
        reply = json.loads(raw)
        if isinstance(reply,dict):
            raise RuntimeError(reply.get('error','Unknown GPU worker error'))
        return reply

    def request(self,op,image=None,args=None):
        if op=='sheet':
            self.last_status = None
        if self.failed:
            return None
        timed_out = threading.Event()
        try:
            starting = self.process is None
            if starting:
                cmd = [sys.executable]
                if not getattr(sys,'frozen',False):
                    cmd.extend(['-B',str(Path(__file__).with_name('engine.py'))])
                self.process = subprocess.Popen(cmd+['--gpu-images'],stdin=subprocess.PIPE,
                    stdout=subprocess.PIPE,stderr=subprocess.DEVNULL,
                    env={**os.environ,'OPENCV_OPENCL_DEVICE':':GPU:'})
            proc = self.process
            def expire():
                timed_out.set()
                proc.kill()
            timeout = threading.Timer(90,expire)
            timeout.daemon = True
            timeout.start()
            try:
                if starting:
                    _,ready = self.response(proc)
                    if ready!='ready':
                        raise RuntimeError('OpenCL worker did not initialize')
                shape = image.shape if image is not None else None
                proc.stdin.write((json.dumps([op,shape,args])+'\n').encode())
                if image is not None:
                    proc.stdin.write(memoryview(np.ascontiguousarray(image)).cast('B'))
                proc.stdin.flush()
                name,result = self.response(proc)
            finally:
                timeout.cancel()
            if op=='patches' and (len(result)!=len(args) or any(
                    p is not None and len(base64.b64decode(p,validate=True))!=48*48 for p in result)):
                raise ValueError('Invalid patch batch')
            if op=='match' and any(not (0<=x<=self.width-shape[1] and
                    0<=y<=self.height-shape[0] and args<=score<=1.001) for x,y,score in result):
                raise ValueError('Invalid match')
            if op=='sheet':
                self.height,self.width = shape
            self.name = name
            return result
        except (OSError,ValueError,TypeError,MemoryError,RuntimeError,subprocess.SubprocessError) as error:
            reason = failure_reason(error)
            if timed_out.is_set():
                reason = 'GPU worker timed out after 90 seconds'
            phase = {'sheet':'OpenCL setup or sheet upload','patches':'Crop preprocessing',
                     'match':'Template matching'}[op]
            self.reason = f'{phase} · {reason}'
            self.failed = True
            self.close()
            return None

    def status(self,stage):
        label = stage+' · '+('CPU fallback · '+self.reason if self.failed else
                f'OpenCL GPU selected · {self.name} · PID {self.process.pid} · CPU also possible')
        if label!=self.last_status:
            self.report(label)
            self.last_status = label
