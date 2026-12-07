using System;
using Bpcg.Core;
using Bpcg.Numerics;

namespace Bpcg.Planet;

/// <summary>
/// 가벼운 기후: 위도 띠 강수, 기온, 잠재 증발산, Budyko 유출 (src/bpcg/planet/climate.py, docs/pipeline.md 4.5).
/// </summary>
/// <remarks>Budyko 의 tanh 는 numpy 자체 구현(<see cref="NpUfunc.Tanh"/>)을 씁니다(libm 과 1 ulp 다름).</remarks>
public static class Climate
{
    public const long StreamPrecipNoise = 331;
    public const long StreamTemperatureNoise = 332;
    public const long StreamRainWobble = 333;
    public const long StreamWindGust = 334;
    public const double PrecipNoiseFrequency = 3.0;
    public const int PrecipNoiseOctaves = 5;

    /// <summary>위 노이즈(fbm 5옥타브)의 표준편차. 이 값으로 나누면 설정값이 곧 흔들림의 표준편차가 됩니다.</summary>
    private const double NoiseStd = 0.16;

    /// <summary>칸마다 위도 φ = asin(p̂·axis) [rad] (latitude_rad). 평면 그래프는 latDeg [°] 가 필요합니다.</summary>
    public static double[] LatitudeRad(CellGraph graph, Config cfg, double? latDeg = null)
    {
        if (graph.Kind == "sphere")
        {
            if (latDeg is not null)
            {
                throw new ArgumentException("구면 그래프에서는 lat_deg 를 주지 않습니다 (자전축으로 계산)");
            }
            double[] axis = cfg.FArray("planet.axis");
            double norm = axis.Length == 3 ? LinAlg.Norm3(axis) : 0.0;
            if (axis.Length != 3 || !(norm > 0))
            {
                throw new ArgumentException("planet.axis 는 길이가 0 이 아닌 3차원 벡터여야 합니다");
            }
            double a0 = axis[0] / norm;
            double a1 = axis[1] / norm;
            double a2 = axis[2] / norm;
            double[] unit = graph.Unit();
            double[] phi = new double[graph.NCells];
            Parallelism.For(0, phi.Length, c =>
            {
                double d = (unit[c * 3] * a0) + (unit[(c * 3) + 1] * a1) + (unit[(c * 3) + 2] * a2);
                phi[c] = Math.Asin(NpMath.Clip(d, -1.0, 1.0));
            });
            return phi;
        }
        if (latDeg is not double lat)
        {
            throw new ArgumentException("평면 그래프에는 위도 lat_deg [°] 를 줘야 합니다");
        }
        if (!(-90.0 <= lat && lat <= 90.0))
        {
            throw new ArgumentException($"lat_deg 는 -90~90 이어야 합니다: {lat}");
        }
        double[] o = new double[graph.NCells];
        Array.Fill(o, NpMath.Radians(lat));
        return o;
    }

    /// <summary>기온 T = T_eq − (T_eq − T_pole)·sin²φ − lapse·max(z, 0) [°C] (surface_temperature). z 가 null 이면 0.</summary>
    public static double[] SurfaceTemperature(double[] latitude, double[]? z, Config cfg)
    {
        double tEq = cfg.F("climate.t_equator_c");
        double dT = tEq - cfg.F("climate.t_pole_c");
        double lapse = cfg.F("climate.lapse_rate_c_per_m");
        double[] t = new double[latitude.Length];
        Parallelism.For(0, t.Length, c =>
        {
            double s = Math.Sin(latitude[c]);
            t[c] = tEq - (dT * (s * s));
            if (z is not null)
            {
                t[c] -= lapse * Math.Max(z[c], 0.0);
            }
        });
        return t;
    }

    /// <summary>
    /// 강이 산을 다 깎은 뒤, 바이옴·흙·농사에 쓰는 지역 기후를 셉니다. 위도만 따르는 기온과 비에 세 가지를 더합니다.
    /// 바람이 바다에서 실어 온 비(내륙과 산 너머는 마름), 높은 땅의 추위, 뭍의 기온과 비 띠의 굽이입니다.
    /// 강과 산 높이를 정하는 계산에는 넣지 않습니다. 설정에 이 키들이 모두 없으면 null 입니다.
    /// </summary>
    public static (double[] Temperature, double[] Precip, double[] Pet)? RegionalClimate(
        CellGraph graph, Config cfg, double[] temperature, double[] precip, double[] z, bool[] ocean)
    {
        double inland = cfg.FOr("climate.rain_inland_m", 0.0);
        double lapse = cfg.F("climate.lapse_rate_c_per_m");
        double extraLapse = cfg.FOr("climate.biome_lapse_rate_c_per_m", lapse) - lapse;
        double noise = cfg.FOr("climate.t_noise_c", 0.0);
        double wobble = NpMath.Radians(cfg.FOr("climate.rain_wobble_deg", 0.0));
        if (inland == 0.0 && extraLapse == 0.0 && noise == 0.0 && wobble == 0.0)
        {
            return null;
        }
        int n = graph.NCells;
        double[] t = (double[])temperature.Clone();
        double[] Wiggle(long stream) => Noise.Fbm3(
            Uplift.NoisePoints(graph, cfg.F("planet.radius_m")), Plates.SubSeed(cfg.I("planet.seed"), stream),
            PrecipNoiseOctaves, frequency: PrecipNoiseFrequency);
        double[]? xi = noise == 0.0 ? null : Wiggle(StreamTemperatureNoise);
        Parallelism.For(0, n, c =>
        {
            // 바다는 데워지고 식는 데 오래 걸려 온도가 위도를 거의 그대로 따르므로 뭍만 바꿉니다.
            if (!ocean[c])
            {
                t[c] += (xi is null ? 0.0 : xi[c] * noise / NoiseStd) - (extraLapse * Math.Max(z[c], 0.0));
            }
        });
        double[] p = precip;
        if (wobble != 0.0)
        {
            // 비 띠가 경도에 따라 남북으로 굽이칩니다 (지구의 적도 비구름 띠도 대륙과 계절풍을 따라 오르내림).
            double[] phi = LatitudeRad(graph, cfg);
            double[] shift = Wiggle(StreamRainWobble);
            Func<double, double> rain = RainBand(cfg);
            double[] bent = new double[n];
            Parallelism.For(0, n, c => bent[c] = ocean[c] ? precip[c] : precip[c] * rain(phi[c] + (shift[c] * wobble / NoiseStd)) / rain(phi[c]));
            p = bent;
        }
        if (inland != 0.0)
        {
            p = WindRain(graph, cfg, p, z, ocean, inland);
        }
        double petPer = cfg.F("climate.pet_per_degc_m_per_yr");
        double petBase = cfg.F("climate.pet_base_m_per_yr");
        double[] pet = new double[n];
        Parallelism.For(0, n, c => pet[c] = (petPer * Math.Max(t[c], 0.0)) + petBase);
        return (t, p, pet);
    }

    /// <summary>
    /// 칸마다 바람이 불어오는 쪽으로 거슬러 가며 바다를 찾습니다. 멀수록, 도중에 높은 산이 있을수록 수증기가 덜 남습니다.
    /// 바람은 지구처럼 저위도와 극 가까이에서 동쪽, 중위도에서 서쪽에서 불어옵니다. 뭍 전체의 평균 강수는 그대로 둡니다.
    /// </summary>
    private static double[] WindRain(CellGraph graph, Config cfg, double[] precip, double[] z, bool[] ocean, double inland)
    {
        const int Steps = 60;
        const double DrySide = 0.25; // 수증기가 다 빠진 곳에도 남는 몫
        double[] tilts = [0.0, 0.4, 0.8]; // 바람의 남북 기울기(동서 1 에 대한 비). 한 해 동안 바뀌는 바람을 세 방향으로 평균
        if (graph.Kind != "sphere")
        {
            throw new ArgumentException("climate.rain_inland_m 은 구면 그래프에서만 씁니다");
        }
        double shadow = cfg.F("climate.rain_shadow_m");
        double radius = cfg.F("planet.radius_m");
        double[] axis = cfg.FArray("planet.axis");
        double norm = LinAlg.Norm3(axis);
        double ax = axis[0] / norm, ay = axis[1] / norm, az = axis[2] / norm;
        double[] unit = graph.Unit();
        int n = graph.NCells;
        int perFace = (int)Math.Round(Math.Sqrt(n / 6.0));
        double stepM = inland / 20.0;
        double stepRad = stepM / radius;
        // 바람길이 곧은 선이면 비의 경계가 자로 그은 듯하므로, 가는 곳마다 남북으로 휘게 합니다.
        double[] gust = Noise.Fbm3(
            Uplift.NoisePoints(graph, radius), Plates.SubSeed(cfg.I("planet.seed"), StreamWindGust),
            PrecipNoiseOctaves, frequency: 2.0 * PrecipNoiseFrequency);

        // eastward: 바람이 불어오는 쪽이 동쪽이면 +1, 서쪽이면 −1. poleward: 그쪽이 극 쪽이면 +, 적도 쪽이면 −.
        double Moisture(int start, double eastward, double poleward)
        {
            double x = unit[start * 3], y = unit[(start * 3) + 1], w = unit[(start * 3) + 2];
            double here = Math.Max(z[start], 0.0);
            double highest = here;
            int k = 1;
            int cell = start;
            for (; k < Steps; k++)
            {
                // 동쪽 = 자전축 × 위치, 북쪽 = 위치 × 동쪽
                double ex = (ay * w) - (az * y), ey = (az * x) - (ax * w), ez = (ax * y) - (ay * x);
                double len = Math.Sqrt((ex * ex) + (ey * ey) + (ez * ez));
                if (len < 1e-9)
                {
                    break;
                }
                ex /= len;
                ey /= len;
                ez /= len;
                double side = (((x * ax) + (y * ay) + (w * az)) >= 0.0 ? poleward : -poleward) + (gust[cell] * 0.6 / NoiseStd);
                double nx = (y * ez) - (w * ey), ny = (w * ex) - (x * ez), nz = (x * ey) - (y * ex);
                x += stepRad * ((eastward * ex) + (side * nx));
                y += stepRad * ((eastward * ey) + (side * ny));
                w += stepRad * ((eastward * ez) + (side * nz));
                double r = Math.Sqrt((x * x) + (y * y) + (w * w));
                x /= r;
                y /= r;
                w /= r;
                cell = Cubesphere.CellOf(x, y, w, perFace);
                if (ocean[cell])
                {
                    break;
                }
                highest = Math.Max(highest, z[cell]);
            }
            return Math.Exp(-(k * stepM / inland) - ((highest - here) / shadow));
        }

        static double Smooth(double from, double to, double v)
        {
            double s = Math.Clamp((v - from) / (to - from), 0.0, 1.0);
            return s * s * (3.0 - (2.0 * s));
        }

        double[] factor = new double[n];
        Parallelism.For(0, n, c =>
        {
            if (ocean[c])
            {
                return;
            }
            double sinLat = (unit[c * 3] * ax) + (unit[(c * 3) + 1] * ay) + (unit[(c * 3) + 2] * az);
            double lat = Math.Abs(Math.Asin(NpMath.Clip(sinLat, -1.0, 1.0))) * 180.0 / Math.PI;
            double west = Smooth(20.0, 40.0, lat) - Smooth(55.0, 70.0, lat);
            double m = 0.0;
            foreach (double tilt in tilts)
            {
                if (west < 1.0)
                {
                    m += (1.0 - west) * Moisture(c, 1.0, tilt);
                }
                if (west > 0.0)
                {
                    m += west * Moisture(c, -1.0, -tilt);
                }
            }
            factor[c] = DrySide + (m / tilts.Length);
        });

        // 합은 한 스레드에서 차례대로 더합니다 (더하는 순서가 바뀌면 끝자리가 달라짐).
        double[] area = graph.Area;
        double sum = 0.0, all = 0.0;
        for (int c = 0; c < n; c++)
        {
            if (!ocean[c])
            {
                sum += area[c] * factor[c];
                all += area[c];
            }
        }
        double[] result = (double[])precip.Clone();
        if (sum > 0.0)
        {
            double scale = all / sum;
            Parallelism.For(0, n, c =>
            {
                if (!ocean[c])
                {
                    result[c] *= factor[c] * scale;
                }
            });
        }
        return result;
    }

    /// <summary>Budyko(1974) 유출 R = P − ET, ET = P·sqrt((PET/P)·tanh(P/PET)·(1 − e^(−PET/P))) [m/yr] (budyko_runoff).</summary>
    public static double[] BudykoRunoff(double[] precip, double[] pet)
    {
        double[] r = new double[precip.Length];
        Parallelism.For(0, r.Length, c =>
        {
            double p = precip[c];
            double phi = pet[c] / p;
            double et = p * Math.Sqrt(phi * NpUfunc.Tanh(1.0 / phi) * (1.0 - Math.Exp(-phi)));
            r[c] = NpMath.Clip(p - et, 0.0, p);
        });
        return r;
    }

    /// <summary>위도 φ [rad] → 그 위도 띠의 강수 [m/yr] (적도와 중위도에 비가 많음).</summary>
    private static Func<double, double> RainBand(Config cfg)
    {
        double s1 = NpMath.Radians(cfg.F("climate.p_equator_sigma_deg"));
        double phiM = NpMath.Radians(cfg.F("climate.p_midlat_center_deg"));
        double s2 = NpMath.Radians(cfg.F("climate.p_midlat_sigma_deg"));
        double pBase = cfg.F("climate.p_base_m_per_yr");
        double pEq = cfg.F("climate.p_equator");
        double pMid = cfg.F("climate.p_midlat");
        return phi =>
        {
            double a = phi / s1;
            double b = (Math.Abs(phi) - phiM) / s2;
            return pBase + (pEq * Math.Exp(-(a * a))) + (pMid * Math.Exp(-(b * b)));
        };
    }

    /// <summary>
    /// 가벼운 기후 필드 (generate_climate): precip_m_per_yr, temperature_c, pet_m_per_yr, runoff_m_per_yr, runoff_eff_m_per_yr.
    /// z: 해수면 기준 고도 [m] 또는 null(0), seed: 강수 노이즈 시드(null 이면 cfg.planet.seed).
    /// </summary>
    public static FieldSet GenerateClimate(CellGraph graph, Config cfg, double[]? z = null, long? seed = null, double? latDeg = null)
    {
        double[] phi = LatitudeRad(graph, cfg, latDeg);
        int n = graph.NCells;
        if (z is not null && z.Length != n)
        {
            throw new ArgumentException($"z 모양이 칸 수와 다릅니다: ({z.Length},), 기대 ({n},)");
        }
        long s = seed ?? cfg.I("planet.seed");
        Func<double, double> rain = RainBand(cfg);
        double[] band = new double[n];
        Parallelism.For(0, n, c => band[c] = rain(phi[c]));
        double eta = cfg.F("climate.p_noise");
        double[] precip;
        if (eta != 0.0)
        {
            double[] xi = Noise.Fbm3(
                Uplift.NoisePoints(graph, cfg.F("planet.radius_m")), Plates.SubSeed(s, StreamPrecipNoise),
                PrecipNoiseOctaves, frequency: PrecipNoiseFrequency);
            precip = new double[n];
            Parallelism.For(0, n, c =>
            {
                precip[c] = band[c] * Math.Exp((eta * xi[c]) - (0.5 * eta * eta));
            });
        }
        else
        {
            precip = (double[])band.Clone();
        }
        foreach (double v in precip)
        {
            if (!(v > 0))
            {
                throw new ArgumentException("강수가 0 이하인 칸이 있습니다 (p_base_m_per_yr 를 확인하세요)");
            }
        }
        double[] temp = SurfaceTemperature(phi, z, cfg);
        double petPer = cfg.F("climate.pet_per_degc_m_per_yr");
        double petBase = cfg.F("climate.pet_base_m_per_yr");
        double[] pet = new double[n];
        Parallelism.For(0, n, c =>
        {
            pet[c] = (petPer * Math.Max(temp[c], 0.0)) + petBase;
            if (!(pet[c] > 0))
            {
                throw new ArgumentException("잠재 증발산이 0 이하입니다 (pet_base_m_per_yr > 0 이어야 함)");
            }
        });
        double[] runoff = BudykoRunoff(precip, pet);
        double frac = cfg.F("climate.runoff_floor_fraction");
        double floor = cfg.F("climate.runoff_floor_m_per_yr");
        double[] runoffEff = new double[n];
        FieldKernels.MaxProductFloorParallel(runoff, precip, frac, floor, runoffEff);
        return new FieldSet
        {
            ["precip_m_per_yr"] = precip,
            ["temperature_c"] = temp,
            ["pet_m_per_yr"] = pet,
            ["runoff_m_per_yr"] = runoff,
            ["runoff_eff_m_per_yr"] = runoffEff,
        };
    }
}
