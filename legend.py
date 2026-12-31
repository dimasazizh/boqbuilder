"""Shared route colors for the viewer and Revu export."""
from math import hypot

LEGEND = {
    'direct': ('#009765', 'Directly confirmed annotation'),
    'connected': ('#2476d1', 'Size inferred through network connectivity'),
    'conflict': ('#8044bd', 'Conflicting size information'),
    'unresolved': ('#ed790b', 'Unresolved diameter'),
    'connection': ('#dc2447', 'Potentially incorrect connection'),
}


def route_status(method,coords):
    if method=='reference conflict':
        return 'conflict'
    if method=='unresolved':
        return 'unresolved'
    if not method or method=='manual':
        return None
    # A traced path that turns back more than 135 degrees merits inspection.
    points = list(zip(coords[::2],coords[1::2]))
    for a,b,c in zip(points,points[1:],points[2:]):
        x,y = b[0]-a[0],b[1]-a[1]
        u,v = c[0]-b[0],c[1]-b[1]
        if x*u+y*v < -0.7071067812*hypot(x,y)*hypot(u,v):
            return 'connection'
    if 'connected' in method:
        return 'connected'
    if method=='confirmed' or 'leader' in method or 'callout' in method:
        return 'direct'
    return None


def route_color(method,coords):
    return LEGEND.get(route_status(method,coords),('#536578', ''))[0]
