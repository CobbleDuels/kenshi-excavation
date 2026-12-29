// Daylight does not reach the chambers of an underground town. Firelight does.
float roomShade(float x, float z, float reach, float top)
{
    if (reach <= 0.0) return 0.0;
    return (1.0 - smoothstep(reach * 0.88, reach, distance(hookWorld.xz, vec2(x, z)))) * (1.0 - smoothstep(top - 6.0, top, hookWorld.y));
}
vec3 hookLight(vec3 light, vec3 sun, vec3 sky, vec3 n, vec3 v)
{
    float shade = roomShade(PARAM_x0, PARAM_z0, PARAM_r0, PARAM_t0);
    shade = max(shade, roomShade(PARAM_x1, PARAM_z1, PARAM_r1, PARAM_t1));
    shade = max(shade, roomShade(PARAM_x2, PARAM_z2, PARAM_r2, PARAM_t2));
    shade = max(shade, roomShade(PARAM_x3, PARAM_z3, PARAM_r3, PARAM_t3));
    shade = max(shade, roomShade(PARAM_x4, PARAM_z4, PARAM_r4, PARAM_t4));
    shade = max(shade, roomShade(PARAM_x5, PARAM_z5, PARAM_r5, PARAM_t5));
    shade = max(shade, roomShade(PARAM_x6, PARAM_z6, PARAM_r6, PARAM_t6));
    shade *= smoothstep(90.0, 420.0, distance(hookWorld.xz, vec2(PARAM_mouthX, PARAM_mouthZ)));
    if (shade <= 0.0) return light;
    float value = dot(light, vec3(0.2126, 0.7152, 0.0722));
    // Fire is far warmer than any sky: that share of the light stays.
    float fire = smoothstep(0.35, 0.7, (light.r - light.b) / max(light.r, 1e-4));
    float kept = min(1.0, PARAM_level / max(value, 1e-4));
    vec3 dim = mix(vec3(value), light, 0.35) * vec3(1.06, 1.0, 0.9) * kept;
    // The eye is set for the day outside, so a fire has to be stronger to look as it does at night.
    float day = clamp(dot(hookSunColour, vec3(0.2126, 0.7152, 0.0722)), 0.0, 1.0);
    return mix(light, mix(dim, light * (1.0 + 2.6 * day), fire), shade);
}
