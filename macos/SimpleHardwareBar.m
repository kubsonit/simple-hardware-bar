// Simple Hardware Bar for macOS: CPU/GPU temperature, load and power, RAM, VRAM, system disk and network speed in the menu bar.
// For Macs with an M-series processor. Build with build.sh.
#import <AppKit/AppKit.h>
#import <IOKit/IOKitLib.h>
#import <IOKit/IOBSD.h>
#import <IOKit/storage/IOBlockStorageDriver.h>
#import <Metal/Metal.h>
#import <ServiceManagement/ServiceManagement.h>
#import <SystemConfiguration/SystemConfiguration.h>
#import <UserNotifications/UserNotifications.h>
#import <mach/mach.h>
#import <net/if.h>
#import <net/if_dl.h>
#import <net/route.h>
#import <sys/mount.h>
#import <sys/sysctl.h>

static NSString *const None = @"–";

#pragma mark - System Management Controller (temperatures)

typedef struct { uint8_t major, minor, build, reserved; uint16_t release; } SmcVersion;
typedef struct { uint16_t version, length; uint32_t cpu, gpu, memory; } SmcLimits;
typedef struct { uint32_t size, type; uint8_t attributes; } SmcKeyInfo;
typedef struct {
    uint32_t key;
    SmcVersion version;
    SmcLimits limits;
    SmcKeyInfo info;
    uint8_t result, status, command;
    uint32_t index;
    uint8_t bytes[32];
} SmcData;
_Static_assert(sizeof(SmcData) == 80, "the layout the driver expects");

@interface Smc : NSObject
@property (readonly) NSArray<NSNumber *> *cpuKeys, *gpuKeys;
@property (readonly) NSString *status;
@end

@implementation Smc {
    io_connect_t connection;
}

static NSString *KeyName(uint32_t key) {
    char text[5] = { key >> 24, key >> 16, key >> 8, key, 0 };
    return @(text) ?: @"?";
}

- (instancetype)init {
    self = [super init];
    _cpuKeys = _gpuKeys = @[];
    io_service_t service = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("AppleSMC"));
    if (!service) { _status = @"AppleSMC not found"; return self; }
    kern_return_t error = IOServiceOpen(service, mach_task_self(), 0, &connection);
    IOObjectRelease(service);
    if (error) { connection = 0; _status = [NSString stringWithFormat:@"AppleSMC open 0x%08x", error]; return self; }

    // The sensor names differ between the M1, M2, M3 and later chips, so look for them:
    // Tp = performance cores, Te = efficiency cores, Tg = graphics.
    NSMutableArray *cpu = [NSMutableArray new], *gpu = [NSMutableArray new];
    SmcData count = { .key = '#KEY', .command = 5, .info = { .size = 4 } };
    if (![self call:&count]) { _status = @"AppleSMC did not answer"; return self; }
    uint32_t total = OSReadBigInt32(count.bytes, 0);
    for (uint32_t i = 0; i < total; i++) {
        SmcData name = { .command = 8, .index = i };
        if (![self call:&name]) continue;
        uint32_t prefix = name.key >> 16;
        if (prefix != 'Tp' && prefix != 'Te' && prefix != 'Tg') continue;
        SmcData info = { .key = name.key, .command = 9 };
        if (![self call:&info] || info.info.type != 'flt ' || info.info.size != 4) continue;
        [prefix == 'Tg' ? gpu : cpu addObject:@(name.key)];
    }
    _cpuKeys = cpu;
    _gpuKeys = gpu;
    _status = cpu.count && gpu.count ? @"OK" : @"no known temperature sensors";
    return self;
}

- (BOOL)call:(SmcData *)data {
    SmcData output = { 0 };
    size_t size = sizeof output;
    if (!connection || IOConnectCallStructMethod(connection, 2, data, sizeof *data, &output, &size) || output.result) return NO;
    *data = output;
    return YES;
}

- (float)read:(uint32_t)key {
    SmcData data = { .key = key, .command = 5, .info = { .size = 4 } };
    float value = 0;
    if ([self call:&data]) memcpy(&value, data.bytes, 4);
    return value;
}

// The average over all sensors that answer; a sensor of a sleeping core can report 0. 0 when unknown.
- (int)average:(NSArray<NSNumber *> *)keys {
    double sum = 0;
    int count = 0;
    for (NSNumber *key in keys) {
        float value = [self read:key.unsignedIntValue];
        if (!(value > 5 && value < 130)) continue;
        sum += value;
        count++;
    }
    return count ? (int)lround(sum / count) : 0;
}

- (NSString *)list:(NSArray<NSNumber *> *)keys {
    NSMutableArray *parts = [NSMutableArray new];
    for (NSNumber *key in keys) [parts addObject:[NSString stringWithFormat:@"%@=%.1f", KeyName(key.unsignedIntValue), [self read:key.unsignedIntValue]]];
    return [parts componentsJoinedByString:@" "];
}

- (void)dealloc { if (connection) IOServiceClose(connection); }
@end

#pragma mark - IOReport (power). Not in Apple's public headers; the same source as the powermetrics tool, but without administrator rights

typedef struct IOReportSubscription *IOReportSubscriptionRef;
extern CFMutableDictionaryRef IOReportCopyChannelsInGroup(CFStringRef group, CFStringRef subgroup, uint64_t a, uint64_t b, uint64_t c) CF_RETURNS_RETAINED;
extern IOReportSubscriptionRef IOReportCreateSubscription(void *a, CFMutableDictionaryRef channels, CFMutableDictionaryRef *subscribed, uint64_t b, CFTypeRef c);
extern CFDictionaryRef IOReportCreateSamples(IOReportSubscriptionRef subscription, CFMutableDictionaryRef channels, CFTypeRef a) CF_RETURNS_RETAINED;
extern CFDictionaryRef IOReportCreateSamplesDelta(CFDictionaryRef before, CFDictionaryRef after, CFTypeRef a) CF_RETURNS_RETAINED;
extern int64_t IOReportSimpleGetIntegerValue(CFDictionaryRef channel, int32_t index);
extern CFStringRef IOReportChannelGetChannelName(CFDictionaryRef channel);
extern CFStringRef IOReportChannelGetUnitLabel(CFDictionaryRef channel);

#pragma mark - Sensors

@interface Sensors : NSObject
@property NSString *cpuName, *gpuName, *cpuTemp, *gpuTemp, *cpuLoad, *gpuLoad, *cpuPower, *gpuPower;
@property NSString *ram, *ramLoad, *vram, *vramLoad, *diskUsed, *diskLoad, *upload, *download;
@property int cpuDegrees, gpuDegrees, ramPercent, vramPercent, diskPercent; // 0 when unknown
@property NSString *peaks;
@end

@implementation Sensors {
    Smc *smc;
    int cpuPeak, gpuPeak;
    NSDate *cpuPeakTime, *gpuPeakTime;
    uint64_t busyTicks, allTicks;
    uint64_t gpuMemoryLimit;
    IOReportSubscriptionRef energy;
    CFMutableDictionaryRef energyChannels;
    NSDictionary *energySample;
    double energyTime;
    io_service_t diskDriver;
    uint64_t diskBusy;
    double diskTime;
    int diskTicks;
    NSString *netName;
    uint64_t sent, received;
    double netTime;
}

static double Now(void) { return clock_gettime_nsec_np(CLOCK_UPTIME_RAW) / 1e9; }

static NSString *SysctlString(const char *name) {
    char text[256] = "";
    size_t size = sizeof text - 1;
    return sysctlbyname(name, text, &size, NULL, 0) ? @"" : @(text) ?: @"";
}

// "Apple M3 Pro" -> "M3 Pro"
+ (NSString *)shortName:(NSString *)name {
    return [[name stringByReplacingOccurrencesOfString:@"Apple" withString:@""] stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet];
}

+ (NSString *)formatMemory:(double)used of:(double)total {
    const double GB = 1024.0 * 1024 * 1024;
    return [NSString localizedStringWithFormat:@"%.1f / %.1f GB", used / GB, total / GB];
}

+ (NSString *)formatRate:(double)bytesPerSecond {
    double kb = round(bytesPerSecond / 1024);
    return kb < 1024 ? [NSString stringWithFormat:@"%.0f KB/s", kb] : [NSString localizedStringWithFormat:@"%.1f MB/s", bytesPerSecond / 1024 / 1024];
}

// Decimal units, as in Finder.
+ (NSString *)formatDisk:(double)used of:(double)total {
    if (total < 999.5e9) return [NSString stringWithFormat:@"%.0f / %.0f GB", used / 1e9, total / 1e9];
    NSNumberFormatter *f = [NSNumberFormatter new];
    f.minimumFractionDigits = 0;
    f.maximumFractionDigits = 2;
    f.minimumIntegerDigits = 1;
    return [NSString localizedStringWithFormat:@"%.2f / %@ TB", used / 1e12, [f stringFromNumber:@(total / 1e12)]];
}

// Energy in joules. The unit differs between chips.
+ (double)joules:(int64_t)value unit:(NSString *)unit {
    unit = [unit stringByTrimmingCharactersInSet:NSCharacterSet.whitespaceCharacterSet];
    return [unit isEqual:@"mJ"] ? value / 1e3 : [unit isEqual:@"uJ"] || [unit isEqual:@"µJ"] ? value / 1e6 : [unit isEqual:@"nJ"] ? value / 1e9 : -1;
}

- (instancetype)init {
    self = [super init];
    smc = [Smc new];
    _cpuName = [Sensors shortName:SysctlString("machdep.cpu.brand_string")];
    _gpuName = @"";
    _cpuTemp = _gpuTemp = _cpuLoad = _gpuLoad = _cpuPower = _gpuPower = _ram = _ramLoad = _vram = _vramLoad = _diskUsed = _diskLoad = _upload = _download = None;
    gpuMemoryLimit = MTLCreateSystemDefaultDevice().recommendedMaxWorkingSetSize;

    CFMutableDictionaryRef channels = IOReportCopyChannelsInGroup(CFSTR("Energy Model"), NULL, 0, 0, 0);
    if (channels) {
        energy = IOReportCreateSubscription(NULL, channels, &energyChannels, 0, NULL);
        CFRelease(channels);
    }
    [self findDisk];
    [self updatePeaks];
    return self;
}

- (void)read {
    [self readCpu];
    [self readGpu];
    [self readPower];
    self.cpuDegrees = [smc average:smc.cpuKeys];
    self.gpuDegrees = [smc average:smc.gpuKeys];
    self.cpuTemp = self.cpuDegrees ? [NSString stringWithFormat:@"%d°C", self.cpuDegrees] : None;
    self.gpuTemp = self.gpuDegrees ? [NSString stringWithFormat:@"%d°C", self.gpuDegrees] : None;
    [self updatePeaks];
    [self readRam];
    [self readDisk];
    [self readNet];
}

- (void)readCpu {
    host_cpu_load_info_data_t info;
    mach_msg_type_number_t count = HOST_CPU_LOAD_INFO_COUNT;
    self.cpuLoad = None;
    if (host_statistics(mach_host_self(), HOST_CPU_LOAD_INFO, (host_info_t)&info, &count)) return;
    uint64_t busy = (uint64_t)info.cpu_ticks[CPU_STATE_USER] + info.cpu_ticks[CPU_STATE_SYSTEM] + info.cpu_ticks[CPU_STATE_NICE], all = busy + info.cpu_ticks[CPU_STATE_IDLE];
    if (allTicks && all > allTicks && busy >= busyTicks) self.cpuLoad = [NSString stringWithFormat:@"%.0f%%", 100.0 * (busy - busyTicks) / (all - allTicks)];
    busyTicks = busy;
    allTicks = all;
}

- (void)readGpu {
    self.gpuLoad = self.vram = self.vramLoad = None;
    self.vramPercent = 0;
    io_service_t gpu = IOServiceGetMatchingService(kIOMainPortDefault, IOServiceMatching("IOAccelerator"));
    if (!gpu) return;
    if (!self.gpuName.length) {
        NSNumber *cores = CFBridgingRelease(IORegistryEntrySearchCFProperty(gpu, kIOServicePlane, CFSTR("gpu-core-count"), NULL, kIORegistryIterateRecursively | kIORegistryIterateParents));
        if ([cores isKindOfClass:NSNumber.class]) self.gpuName = [NSString stringWithFormat:@"%@ cores", cores];
    }
    NSDictionary *stats = CFBridgingRelease(IORegistryEntryCreateCFProperty(gpu, CFSTR("PerformanceStatistics"), NULL, 0));
    IOObjectRelease(gpu);
    if (![stats isKindOfClass:NSDictionary.class]) return;
    NSNumber *load = stats[@"Device Utilization %"], *used = stats[@"In use system memory"];
    if (load) self.gpuLoad = [NSString stringWithFormat:@"%d%%", MIN(100, load.intValue)];
    // The processor and the graphics share the memory; the total is what macOS lets the graphics use.
    if (used && gpuMemoryLimit) {
        self.vram = [Sensors formatMemory:used.doubleValue of:gpuMemoryLimit];
        self.vramPercent = (int)round(100 * used.doubleValue / gpuMemoryLimit);
        self.vramLoad = [NSString stringWithFormat:@"%d%%", self.vramPercent];
    }
}

- (void)readPower {
    self.cpuPower = self.gpuPower = None;
    if (!energy) return;
    NSDictionary *sample = CFBridgingRelease(IOReportCreateSamples(energy, energyChannels, NULL));
    double now = Now(), seconds = now - energyTime;
    if (sample && energySample && seconds > 0) {
        NSDictionary *delta = CFBridgingRelease(IOReportCreateSamplesDelta((__bridge CFDictionaryRef)energySample, (__bridge CFDictionaryRef)sample, NULL));
        double cpu = -1, gpu = -1;
        for (id item in delta[@"IOReportChannels"]) {
            CFDictionaryRef channel = (__bridge CFDictionaryRef)item;
            NSString *name = (__bridge NSString *)IOReportChannelGetChannelName(channel);
            // Ultra chips have one channel for each half, e.g. "DIE_0_CPU Energy".
            BOOL isCpu = [name hasSuffix:@"CPU Energy"], isGpu = [name hasSuffix:@"GPU Energy"];
            if (!isCpu && !isGpu) continue;
            double joules = [Sensors joules:IOReportSimpleGetIntegerValue(channel, 0) unit:(__bridge NSString *)IOReportChannelGetUnitLabel(channel)];
            if (joules < 0) continue;
            if (isCpu) cpu = MAX(cpu, 0) + joules; else gpu = MAX(gpu, 0) + joules;
        }
        if (cpu >= 0) self.cpuPower = [Sensors formatWatts:cpu / seconds];
        if (gpu >= 0) self.gpuPower = [Sensors formatWatts:gpu / seconds];
    }
    energySample = sample;
    energyTime = now;
}

// These chips often use less than a watt, so small values get one decimal.
+ (NSString *)formatWatts:(double)watts {
    return watts < 9.95 ? [NSString localizedStringWithFormat:@"%.1f W", watts] : [NSString stringWithFormat:@"%.0f W", watts];
}

- (void)updatePeaks {
    if (self.cpuDegrees > cpuPeak) { cpuPeak = self.cpuDegrees; cpuPeakTime = NSDate.date; }
    if (self.gpuDegrees > gpuPeak) { gpuPeak = self.gpuDegrees; gpuPeakTime = NSDate.date; }
    NSString *(^line)(int, NSDate *) = ^(int peak, NSDate *time) {
        return peak ? [NSString stringWithFormat:@"%d°C  at %@", peak, [NSDateFormatter localizedStringFromDate:time dateStyle:NSDateFormatterNoStyle timeStyle:NSDateFormatterShortStyle]] : None;
    };
    self.peaks = [NSString stringWithFormat:@"Highest temperatures\nCPU  %@\nGPU  %@", line(cpuPeak, cpuPeakTime), line(gpuPeak, gpuPeakTime)];
}

- (void)resetPeaks {
    cpuPeak = gpuPeak = 0;
    [self updatePeaks];
}

// The same sum as "Memory Used" in Activity Monitor: app memory, wired and compressed.
- (void)readRam {
    vm_statistics64_data_t vm;
    mach_msg_type_number_t count = HOST_VM_INFO64_COUNT;
    self.ram = self.ramLoad = None;
    self.ramPercent = 0;
    if (host_statistics64(mach_host_self(), HOST_VM_INFO64, (host_info64_t)&vm, &count)) return;
    double total = NSProcessInfo.processInfo.physicalMemory;
    double used = ((double)vm.internal_page_count - vm.purgeable_count + vm.wire_count + vm.compressor_page_count) * vm_kernel_page_size;
    self.ram = [Sensors formatMemory:used of:total];
    self.ramPercent = (int)round(100 * used / total);
    self.ramLoad = [NSString stringWithFormat:@"%d%%", self.ramPercent];
}

// Finds the physical disk under the system volume.
- (void)findDisk {
    struct statfs root;
    if (statfs("/", &root)) return;
    const char *name = strncmp(root.f_mntfromname, "/dev/", 5) ? root.f_mntfromname : root.f_mntfromname + 5;
    io_registry_entry_t entry = IOServiceGetMatchingService(kIOMainPortDefault, IOBSDNameMatching(kIOMainPortDefault, 0, name));
    while (entry) {
        if (IOObjectConformsTo(entry, kIOBlockStorageDriverClass)) { diskDriver = entry; return; }
        io_registry_entry_t parent = 0;
        IORegistryEntryGetParentEntry(entry, kIOServicePlane, &parent);
        IOObjectRelease(entry);
        entry = parent;
    }
}

- (void)readDisk {
    if (diskTicks++ % 10 == 0) { // asking for the free space is slower than the rest, and it changes slowly
        NSURL *home = [NSURL fileURLWithPath:NSHomeDirectory()];
        NSDictionary *v = [home resourceValuesForKeys:@[NSURLVolumeTotalCapacityKey, NSURLVolumeAvailableCapacityForImportantUsageKey, NSURLVolumeAvailableCapacityKey] error:nil];
        double total = [v[NSURLVolumeTotalCapacityKey] doubleValue], available = [v[NSURLVolumeAvailableCapacityForImportantUsageKey] doubleValue]; // what Finder shows
        if (available <= 0) available = [v[NSURLVolumeAvailableCapacityKey] doubleValue];
        self.diskUsed = total > 0 ? [Sensors formatDisk:total - available of:total] : None;
        self.diskPercent = total > 0 ? (int)round(100 * (total - available) / total) : 0;
    }
    self.diskLoad = None;
    NSDictionary *stats = diskDriver ? CFBridgingRelease(IORegistryEntryCreateCFProperty(diskDriver, CFSTR(kIOBlockStorageDriverStatisticsKey), NULL, 0)) : nil;
    if (!stats) return;
    // Nanoseconds spent on reading and writing. Requests can overlap, hence the limit of 100%.
    uint64_t busy = [stats[@kIOBlockStorageDriverStatisticsTotalReadTimeKey] unsignedLongLongValue] + [stats[@kIOBlockStorageDriverStatisticsTotalWriteTimeKey] unsignedLongLongValue];
    double now = Now();
    if (diskTime && busy >= diskBusy) self.diskLoad = [NSString stringWithFormat:@"%.0f%%", MIN(100, (busy - diskBusy) / 1e7 / (now - diskTime))];
    diskBusy = busy;
    diskTime = now;
}

// Measures the connection macOS uses to reach the internet (Wi-Fi, cable or VPN).
- (void)readNet {
    self.upload = self.download = None;
    NSDictionary *route = CFBridgingRelease(SCDynamicStoreCopyValue(NULL, CFSTR("State:/Network/Global/IPv4")));
    if (!route) route = CFBridgingRelease(SCDynamicStoreCopyValue(NULL, CFSTR("State:/Network/Global/IPv6")));
    NSString *name = route[@"PrimaryInterface"];
    uint64_t up, down;
    if (!name || ![self readInterface:name sent:&up received:&down]) { netName = nil; return; }
    double now = Now(), seconds = now - netTime;
    if ([name isEqual:netName] && seconds > 0 && up >= sent && down >= received) {
        self.upload = [Sensors formatRate:(up - sent) / seconds];
        self.download = [Sensors formatRate:(down - received) / seconds];
    }
    netName = name;
    sent = up;
    received = down;
    netTime = now;
}

- (BOOL)readInterface:(NSString *)name sent:(uint64_t *)up received:(uint64_t *)down {
    int query[] = { CTL_NET, PF_ROUTE, 0, 0, NET_RT_IFLIST2, (int)if_nametoindex(name.UTF8String) };
    size_t size = 0;
    if (!query[5] || sysctl(query, 6, NULL, &size, NULL, 0)) return NO;
    NSMutableData *buffer = [NSMutableData dataWithLength:size + 1024];
    size = buffer.length;
    if (sysctl(query, 6, buffer.mutableBytes, &size, NULL, 0)) return NO;
    for (const char *p = buffer.bytes, *end = p + size; p + sizeof(struct if_msghdr) <= end; ) {
        const struct if_msghdr *header = (const void *)p;
        if (!header->ifm_msglen) break;
        if (header->ifm_type == RTM_IFINFO2) {
            const struct if_msghdr2 *info = (const void *)p;
            *up = info->ifm_data.ifi_obytes;
            *down = info->ifm_data.ifi_ibytes;
            return YES;
        }
        p += header->ifm_msglen;
    }
    return NO;
}

- (NSString *)report {
    return [@[
        [NSString stringWithFormat:@"%@, macOS %@", SysctlString("hw.model"), NSProcessInfo.processInfo.operatingSystemVersionString],
        [NSString stringWithFormat:@"CPU %@ %@ %@ %@", self.cpuName, self.cpuTemp, self.cpuLoad, self.cpuPower],
        [NSString stringWithFormat:@"GPU %@ %@ %@ %@", self.gpuName, self.gpuTemp, self.gpuLoad, self.gpuPower],
        [NSString stringWithFormat:@"RAM %@ %@", self.ram, self.ramLoad],
        [NSString stringWithFormat:@"VRAM %@ %@", self.vram, self.vramLoad],
        [NSString stringWithFormat:@"DISK used %@ active %@", self.diskUsed, self.diskLoad],
        [NSString stringWithFormat:@"NET %@ up %@ down %@", netName, self.upload, self.download],
        [NSString stringWithFormat:@"Temperature sensors: %@", smc.status],
        [NSString stringWithFormat:@"CPU sensors: %@", [smc list:smc.cpuKeys]],
        [NSString stringWithFormat:@"GPU sensors: %@", [smc list:smc.gpuKeys]],
    ] componentsJoinedByString:@"\n"];
}
@end

#pragma mark - Overheating

// Reports overheating once per episode: above the limit for 30 readings (seconds) in a row,
// then again only after the temperature has dropped 5 degrees below the limit.
@interface OverheatWatch : NSObject
@end

@implementation OverheatWatch {
    int hot;
    BOOL reported;
}

- (BOOL)update:(int)degrees limit:(int)limit {
    if (degrees > limit) hot++;
    else {
        hot = 0;
        if (degrees <= limit - 5) reported = NO;
    }
    if (hot < 30 || reported) return NO;
    return reported = YES;
}

+ (BOOL)selfCheck {
    OverheatWatch *watch = [OverheatWatch new];
    __block int alerts = 0;
    void (^run)(int, int) = ^(int degrees, int seconds) { for (int i = 0; i < seconds; i++) if ([watch update:degrees limit:80]) alerts++; };
    run(81, 29); run(80, 1); run(81, 29); // interrupted: no alert
    if (alerts != 0) return NO;
    run(81, 100); run(78, 5); run(85, 100); // one episode: one alert
    if (alerts != 1) return NO;
    run(75, 1); run(85, 30); // cooled down first: a new alert
    return alerts == 2;
}
@end

#pragma mark - Layout

enum { Cpu, Gpu, Ram, Vram, Disk, Net, Names, Power, Camera, Items, LabelCount = Names }; // the first six are also indexes into Labels
typedef struct { BOOL on[Items]; } Visible;

static NSString *const Labels[] = { @"CPU", @"GPU", @"RAM", @"VRAM", @"DISK", @"NET" };
static NSString *const ItemKeys[] = { @"CPU", @"GPU", @"RAM", @"VRAM", @"DISK", @"NET", @"Names", @"Power", @"Camera" };
static NSString *const ItemTitles[] = { @"CPU", @"GPU", @"RAM", @"VRAM", @"DISK", @"NET", @"CPU and GPU names", @"CPU and GPU power (W)", @"Screenshot button" };
static NSString *const HiddenNames[] = { @"CPU", @"GPU", @"RAM", @"VRAM", @"DISK", @"NET", @"names", @"power", @"camera" };
static const int DefaultColors[] = { 9, 6, 10, 11, 4, 7 };
static NSString *const ColorNames[] = { @"White", @"Gray", @"Red", @"Orange", @"Yellow", @"Lime", @"Green", @"Teal", @"Cyan", @"Blue", @"Violet", @"Pink" };
static const int ColorValues[] = { 0xFFFFFF, 0xB0B0B0, 0xF87171, 0xFB923C, 0xFACC15, 0xA3E635, 0x4ADE80, 0x2DD4BF, 0x22D3EE, 0x60A5FA, 0xA78BFA, 0xF472B6 };
enum { ColorCount = 12, Strong = -1, Muted = -2 }; // special colors: they follow the menu bar
static NSString *const LimitNames[] = { @"CPU orange above", @"CPU red above", @"GPU orange above", @"GPU red above" };
static NSString *const LimitKeys[] = { @"CpuOrange", @"CpuRed", @"GpuOrange", @"GpuRed" };
static const int HideOrder[] = { Names, Net, Disk, Power, Vram, Ram, Camera }; // least important first; CPU and GPU always stay
enum { HideSteps = sizeof HideOrder / sizeof *HideOrder };

static int LabelsOn(Visible v) {
    int count = 0;
    for (int i = 0; i < LabelCount; i++) count += v.on[i];
    return count;
}

// Hides the least important visible reading. NO when only the essentials are left.
static BOOL HideNext(Visible *v) {
    for (int n = 0; n < HideSteps; n++) {
        int i = HideOrder[n];
        if (!v->on[i] || (i < LabelCount && LabelsOn(*v) == 1)) continue;
        v->on[i] = NO;
        return YES;
    }
    return NO;
}

// 0 = normal, 1 = orange, 2 = red
static int Level(int value, int orange, int red) { return value > red ? 2 : value > orange ? 1 : 0; }

static int Warn(int value, int orange, int red) {
    int level = Level(value, orange, red);
    return level == 0 ? Strong : level == 1 ? 0xFF9F2E : 0xFF5252;
}

// The colors are chosen for a dark menu bar, so a light one gets a darker shade.
static NSColor *Shade(int rgb, BOOL light) {
    if (rgb == Strong) return light ? NSColor.blackColor : NSColor.whiteColor;
    if (rgb == Muted) return [NSColor colorWithSRGBRed:light ? 0.25 : 0.8 green:light ? 0.25 : 0.8 blue:light ? 0.25 : 0.8 alpha:1];
    double f = light ? 0.55 : 1;
    return [NSColor colorWithSRGBRed:(rgb >> 16 & 255) / 255.0 * f green:(rgb >> 8 & 255) / 255.0 * f blue:(rgb & 255) / 255.0 * f alpha:1];
}

@interface Layout : NSObject
@property NSImage *image;
@property CGFloat width, cameraLeft; // where the camera part starts
@end
@implementation Layout
@end

typedef struct { int colors[LabelCount], limits[4]; } Look;

static Layout *MakeLayout(Sensors *s, Visible fit, Look look, BOOL saved, CGFloat height) {
    static NSFont *plain, *bold;
    static NSMutableDictionary *widths;
    static dispatch_once_t once;
    dispatch_once(&once, ^{
        plain = [NSFont monospacedDigitSystemFontOfSize:9.5 weight:NSFontWeightMedium];
        bold = [NSFont monospacedDigitSystemFontOfSize:9.5 weight:NSFontWeightSemibold];
        widths = [NSMutableDictionary new];
    });
    const CGFloat gap = 5, side = 7, row = 11;
    CGFloat top = floor(height / 2 - row), bottom = floor(height / 2), middle = round((height - row) / 2);

    CGFloat (^size)(NSString *, NSFont *) = ^CGFloat(NSString *text, NSFont *font) { return ceil([text sizeWithAttributes:@{ NSFontAttributeName: font }].width); };
    CGFloat (^w)(NSString *) = ^CGFloat(NSString *text) { return size(text, plain); };
    CGFloat (^v)(NSString *) = ^CGFloat(NSString *text) { return size(text, bold); };
    // Column widths fit the longest texts so the readings do not jump around.
    CGFloat (^column)(NSString *) = ^CGFloat(NSString *text) {
        NSNumber *known = widths[text];
        if (!known) widths[text] = known = @(v(text));
        return known.doubleValue;
    };

    // Lay everything out from left to right first, because the image needs the final width.
    NSMutableArray<void (^)(BOOL)> *draw = [NSMutableArray new];
    __block CGFloat pen = 0;
    void (^put)(NSString *, NSFont *, int, CGFloat, CGFloat) = ^(NSString *text, NSFont *font, int color, CGFloat x, CGFloat y) {
        // Flipped image: y is the top of the row; the text line is a little higher than the row.
        CGFloat up = (ceil(font.ascender - font.descender) - row) / 2;
        [draw addObject:^(BOOL light) { [text drawAtPoint:NSMakePoint(x, y - up) withAttributes:@{ NSFontAttributeName: font, NSForegroundColorAttributeName: Shade(color, light) }]; }];
    };
    void (^title)(int, CGFloat, CGFloat) = ^(int i, CGFloat x, CGFloat y) { put(Labels[i], bold, ColorValues[look.colors[i]], x, y); };
    void (^right)(NSString *, int, CGFloat, CGFloat) = ^(NSString *text, int color, CGFloat x, CGFloat y) { put(text, bold, color, x - v(text), y); };
    void (^nextGroup)(void) = ^{
        if (!pen) return;
        CGFloat x = pen + side;
        [draw addObject:^(BOOL light) {
            [[Shade(Strong, light) colorWithAlphaComponent:0.27] set];
            NSRectFillUsingOperation(NSMakeRect(x, top + 3, 1, 2 * row - 6), NSCompositingOperationSourceOver);
        }];
        pen += 2 * side + 1;
    };
    // Groups with one title and two short rows.
    void (^pair)(int, NSString *, NSString *, int, NSString *, NSString *, CGFloat) = ^(int i, NSString *name1, NSString *value1, int color1, NSString *name2, NSString *value2, CGFloat valueWidth) {
        if (!fit.on[i]) return;
        nextGroup();
        title(i, pen, top);
        pen += v(Labels[i]) + gap;
        put(name1, plain, Muted, pen, top);
        put(name2, plain, Muted, pen, bottom);
        pen += MAX(w(name1), w(name2)) + gap + valueWidth;
        right(value1, color1, pen, top);
        right(value2, Strong, pen, bottom);
    };

    BOOL cpu = fit.on[Cpu], gpu = fit.on[Gpu], ram = fit.on[Ram], vram = fit.on[Vram];
    if (cpu || gpu) {
        CGFloat y1 = gpu ? top : middle, y2 = cpu ? bottom : middle;
        if (cpu) title(Cpu, pen, y1);
        if (gpu) title(Gpu, pen, y2);
        pen += MAX(column(@"CPU"), column(@"GPU"));
        if (fit.on[Names]) {
            pen += gap;
            if (cpu) put(s.cpuName, plain, Strong, pen, y1);
            if (gpu) put(s.gpuName, plain, Strong, pen, y2);
            pen += MAX(cpu ? w(s.cpuName) : 0, gpu ? w(s.gpuName) : 0);
        }
        pen += gap + column(@"100°C");
        if (cpu) right(s.cpuTemp, Warn(s.cpuDegrees, look.limits[0], look.limits[1]), pen, y1);
        if (gpu) right(s.gpuTemp, Warn(s.gpuDegrees, look.limits[2], look.limits[3]), pen, y2);
        pen += gap + column(@"100%");
        if (cpu) right(s.cpuLoad, Strong, pen, y1);
        if (gpu) right(s.gpuLoad, Strong, pen, y2);
        if (fit.on[Power]) {
            pen += gap + column(@"888 W");
            if (cpu) right(s.cpuPower, Strong, pen, y1);
            if (gpu) right(s.gpuPower, Strong, pen, y2);
        }
    }
    if (ram || vram) {
        nextGroup();
        CGFloat y1 = vram ? top : middle, y2 = ram ? bottom : middle;
        if (ram) title(Ram, pen, y1);
        if (vram) title(Vram, pen, y2);
        pen += column(vram ? @"VRAM" : @"RAM") + gap;
        if (ram) put(s.ram, bold, Strong, pen, y1);
        if (vram) put(s.vram, bold, Strong, pen, y2);
        BOOL large = NSProcessInfo.processInfo.physicalMemory >= 100ull << 30;
        pen += column(large ? @"188,8 / 188,8 GB" : @"88,8 / 88,8 GB") + gap + column(@"100%");
        if (ram) right(s.ramLoad, Warn(s.ramPercent, 90, 95), pen, y1);
        if (vram) right(s.vramLoad, Warn(s.vramPercent, 90, 95), pen, y2);
    }
    pair(Disk, @"used", s.diskUsed, Warn(s.diskPercent, 90, 95), @"active", s.diskLoad, MAX(column(@"888 / 888 GB"), v(s.diskUsed)));
    pair(Net, @"↑", s.upload, Strong, @"↓", s.download, MAX(column(@"8888 KB/s"), column(@"888,8 MB/s")));

    Layout *layout = [Layout new];
    layout.cameraLeft = CGFLOAT_MAX;
    if (fit.on[Camera]) {
        nextGroup();
        layout.cameraLeft = pen - side;
        NSImage *symbol = [NSImage imageWithSystemSymbolName:saved ? @"checkmark" : @"camera" accessibilityDescription:nil];
        symbol = [symbol imageWithSymbolConfiguration:[NSImageSymbolConfiguration configurationWithPointSize:13 weight:NSFontWeightRegular]];
        CGFloat slot = 19, x = pen + (slot - symbol.size.width) / 2, y = (height - symbol.size.height) / 2;
        [draw addObject:^(BOOL light) {
            NSImage *tinted = [symbol imageWithSymbolConfiguration:[NSImageSymbolConfiguration configurationWithPaletteColors:@[Shade(saved ? 0x4ADE80 : Strong, light)]]];
            [tinted drawInRect:NSMakeRect(x, y, symbol.size.width, symbol.size.height) fromRect:NSZeroRect operation:NSCompositingOperationSourceOver fraction:1 respectFlipped:YES hints:nil];
        }];
        pen += slot;
    }
    layout.width = pen;
    // Drawn again for every menu bar, because it can be dark on one display and light on another.
    layout.image = [NSImage imageWithSize:NSMakeSize(pen, height) flipped:YES drawingHandler:^BOOL(NSRect rect) {
        BOOL light = [[NSAppearance.currentDrawingAppearance bestMatchFromAppearancesWithNames:@[NSAppearanceNameAqua, NSAppearanceNameDarkAqua]] isEqual:NSAppearanceNameAqua];
        for (void (^step)(BOOL) in draw) step(light);
        return YES;
    }];
    return layout;
}

#pragma mark - The menu bar item

@interface Bar : NSObject <NSApplicationDelegate, NSMenuDelegate, UNUserNotificationCenterDelegate>
@end

@implementation Bar {
    NSStatusItem *item;
    NSMenu *menu, *shotMenu;
    NSMenuItem *alertItem, *loginItem;
    Sensors *sensors;
    dispatch_queue_t queue; // the sensors are read here, one reading at a time
    BOOL reading;
    Visible shown;
    Look look;
    BOOL alertsOn;
    OverheatWatch *cpuWatch, *gpuWatch;
    NSTimer *timer;
    Layout *layout;
    NSString *drawn, *hidden; // what is on screen now; what did not fit, for the tooltip
    int squeeze; // extra readings hidden because macOS did not show the item
    NSString *surroundings; // what decides about the room; when it changes, try the full width again
    NSDate *shotTime;
    NSRunningApplication *lastApp;
}

- (void)applicationDidFinishLaunching:(NSNotification *)notification {
    NSUserDefaults *settings = NSUserDefaults.standardUserDefaults;
    for (int i = 0; i < Items; i++) {
        id saved = [settings objectForKey:[@"Show" stringByAppendingString:ItemKeys[i]]];
        shown.on[i] = saved ? [saved boolValue] : YES;
    }
    if (!LabelsOn(shown)) shown.on[Cpu] = YES;
    for (int i = 0; i < LabelCount; i++) {
        look.colors[i] = DefaultColors[i];
        NSString *saved = [settings stringForKey:[Labels[i] stringByAppendingString:@"Color"]];
        for (int c = 0; c < ColorCount; c++) if ([ColorNames[c] isEqual:saved]) look.colors[i] = c;
    }
    const int limits[] = { 60, 80, 60, 80 };
    for (int i = 0; i < 4; i++) look.limits[i] = [settings objectForKey:LimitKeys[i]] ? (int)[settings integerForKey:LimitKeys[i]] : limits[i];
    alertsOn = [settings objectForKey:@"Alert"] ? [settings boolForKey:@"Alert"] : YES;
    cpuWatch = [OverheatWatch new];
    gpuWatch = [OverheatWatch new];
    hidden = @"";

    [self makeMenus];
    item = [NSStatusBar.systemStatusBar statusItemWithLength:NSVariableStatusItemLength];
    item.autosaveName = @"SimpleHardwareBar"; // macOS remembers where the user dragged it
    item.button.imagePosition = NSImageOnly;
    item.button.title = @"";
    item.button.target = self;
    item.button.action = @selector(clicked:);
    [item.button sendActionOn:NSEventMaskLeftMouseUp | NSEventMaskRightMouseUp];

    UNUserNotificationCenter *center = UNUserNotificationCenter.currentNotificationCenter;
    center.delegate = self;
    if (alertsOn) [self askForNotifications];
    if (![settings boolForKey:@"Started"]) { // the first start: like the Windows version, run at every login
        [settings setBool:YES forKey:@"Started"];
        [SMAppService.mainAppService registerAndReturnError:nil];
    }

    NSNotificationCenter *workspace = NSWorkspace.sharedWorkspace.notificationCenter;
    lastApp = NSWorkspace.sharedWorkspace.frontmostApplication;
    [workspace addObserver:self selector:@selector(appActivated:) name:NSWorkspaceDidActivateApplicationNotification object:nil];
    [workspace addObserver:self selector:@selector(roomChanged) name:NSWorkspaceActiveSpaceDidChangeNotification object:nil];
    [workspace addObserver:self selector:@selector(roomChanged) name:NSWorkspaceScreensDidWakeNotification object:nil];
    [NSNotificationCenter.defaultCenter addObserver:self selector:@selector(roomChanged) name:NSApplicationDidChangeScreenParametersNotification object:nil];

    queue = dispatch_queue_create("sensors", dispatch_queue_attr_make_with_qos_class(NULL, QOS_CLASS_UTILITY, 0));
    dispatch_async(queue, ^{
        Sensors *s = [Sensors new];
        [s read];
        dispatch_async(dispatch_get_main_queue(), ^{
            self->sensors = s;
            [self render];
            self->timer = [NSTimer timerWithTimeInterval:1 target:self selector:@selector(tick) userInfo:nil repeats:YES];
            self->timer.tolerance = 0.1;
            [NSRunLoop.mainRunLoop addTimer:self->timer forMode:NSRunLoopCommonModes]; // also while a menu is open
        });
    });
}

- (void)tick {
    if (reading) return;
    reading = YES;
    dispatch_async(queue, ^{
        @autoreleasepool { [self->sensors read]; }
        dispatch_async(dispatch_get_main_queue(), ^{
            self->reading = NO;
            // Both watches must see every reading, so do not short-circuit.
            BOOL cpuHot = [self->cpuWatch update:self->sensors.cpuDegrees limit:self->look.limits[1]], gpuHot = [self->gpuWatch update:self->sensors.gpuDegrees limit:self->look.limits[3]];
            if (self->alertsOn && (cpuHot || gpuHot)) [self alertCpu:cpuHot gpu:gpuHot];
            // macOS leaves an item out when it does not fit, for example next to a long menu of an app.
            NSWindow *window = self->item.button.window;
            if (window && !(window.occlusionState & NSWindowOcclusionStateVisible) && self->squeeze < HideSteps) self->squeeze++;
            [self render];
        });
    });
}

- (void)roomChanged { surroundings = nil; [self render]; }

- (void)appActivated:(NSNotification *)notification {
    NSRunningApplication *app = notification.userInfo[NSWorkspaceApplicationKey];
    if (app.processIdentifier != getpid()) lastApp = app;
    [self render];
}

// The room for this item: the smallest over all displays, because every menu bar shows the same picture.
- (CGFloat)room {
    NSArray *windows = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly, kCGNullWindowID));
    NSRect own = item.button.window.frame;
    CGFloat room = CGFLOAT_MAX, zero = NSMaxY(NSScreen.screens.firstObject.frame);
    for (NSScreen *screen in NSScreen.screens) {
        NSRect frame = screen.frame, area = screen.auxiliaryTopRightArea; // to the right of the camera housing
        CGFloat left = NSIsEmptyRect(area) ? NSMidX(frame) : NSMinX(area), top = zero - NSMaxY(frame), used = 0;
        NSMutableSet *seen = [NSMutableSet new];
        for (NSDictionary *info in windows) {
            CGRect r;
            if ([info[(id)kCGWindowLayer] intValue] != kCGStatusWindowLevel || !CGRectMakeWithDictionaryRepresentation((CFDictionaryRef)info[(id)kCGWindowBounds], &r)) continue;
            if (r.origin.y < top - 1 || r.origin.y > top + 20 || r.size.height > 50 || CGRectGetMidX(r) < NSMinX(frame) || CGRectGetMidX(r) > NSMaxX(frame)) continue;
            if ([info[(id)kCGWindowOwnerPID] intValue] == getpid() || (fabs(r.origin.x - own.origin.x) < 2 && fabs(r.size.width - own.size.width) < 2)) continue; // this item
            NSNumber *place = @(round(r.origin.x));
            if ([seen containsObject:place]) continue;
            [seen addObject:place];
            used += r.size.width;
        }
        room = MIN(room, NSMaxX(frame) - left - used - 24); // 24: the edge and the spacing around this item
    }
    return room;
}

- (void)render {
    if (!sensors) return;
    CGFloat room = self.room;
    NSString *around = [NSString stringWithFormat:@"%.0f %d", room, lastApp.processIdentifier];
    if (![around isEqual:surroundings]) { surroundings = around; squeeze = 0; }
    BOOL saved = shotTime && -shotTime.timeIntervalSinceNow < 2;
    CGFloat height = NSStatusBar.systemStatusBar.thickness;

    Visible fit = shown;
    for (int i = 0; i < squeeze; i++) HideNext(&fit);
    Layout *next = MakeLayout(sensors, fit, look, saved, height);
    while (next.width > room && HideNext(&fit)) next = MakeLayout(sensors, fit, look, saved, height);

    NSMutableArray *missing = [NSMutableArray new];
    for (int i = 0; i < Items; i++)
        if (shown.on[i] && !fit.on[i] && ((i != Names && i != Power) || fit.on[Cpu] || fit.on[Gpu])) [missing addObject:HiddenNames[i]];
    hidden = missing.count ? [@"\nNo room for: " stringByAppendingString:[missing componentsJoinedByString:@", "]] : @"";
    NSString *tip = [sensors.peaks stringByAppendingString:hidden];
    if (![item.button.toolTip isEqual:tip]) item.button.toolTip = tip;

    NSData *state = [NSData dataWithBytes:&fit length:sizeof fit], *colors = [NSData dataWithBytes:&look length:sizeof look];
    NSString *now = [@[sensors.cpuName, sensors.cpuTemp, sensors.cpuLoad, sensors.cpuPower, sensors.gpuName, sensors.gpuTemp, sensors.gpuLoad, sensors.gpuPower, sensors.ram, sensors.ramLoad,
        sensors.vram, sensors.vramLoad, sensors.diskUsed, sensors.diskLoad, sensors.upload, sensors.download, state, colors, @(saved), @(height)] componentsJoinedByString:@"|"];
    if ([now isEqual:drawn]) return;
    drawn = now;
    layout = next;
    item.button.image = next.image;
    item.button.accessibilityLabel = [NSString stringWithFormat:@"Simple Hardware Bar. CPU %@, %@. GPU %@, %@. RAM %@.", sensors.cpuTemp, sensors.cpuLoad, sensors.gpuTemp, sensors.gpuLoad, sensors.ramLoad];
}

#pragma mark Mouse

- (void)clicked:(NSStatusBarButton *)button {
    NSEvent *event = NSApp.currentEvent;
    NSPoint below = NSMakePoint(0, button.isFlipped ? NSMaxY(button.bounds) + 4 : -4);
    if (event.type == NSEventTypeRightMouseUp || event.modifierFlags & NSEventModifierFlagControl) {
        [menu popUpMenuPositioningItem:nil atLocation:below inView:button];
        return;
    }
    CGFloat x = [button convertPoint:event.locationInWindow fromView:nil].x - (button.bounds.size.width - layout.width) / 2;
    if (layout.cameraLeft == CGFLOAT_MAX || x < layout.cameraLeft) {
        NSURL *monitor = [NSWorkspace.sharedWorkspace URLForApplicationWithBundleIdentifier:@"com.apple.ActivityMonitor"];
        if (monitor) [NSWorkspace.sharedWorkspace openApplicationAtURL:monitor configuration:NSWorkspaceOpenConfiguration.configuration completionHandler:nil];
        return;
    }
    below.x = MAX(0, layout.cameraLeft);
    [shotMenu popUpMenuPositioningItem:nil atLocation:below inView:button];
}

#pragma mark Menus

- (NSMenuItem *)add:(NSString *)title to:(NSMenu *)parent action:(SEL)action tag:(NSInteger)tag {
    NSMenuItem *entry = [parent addItemWithTitle:title action:action keyEquivalent:@""];
    entry.target = self;
    entry.tag = tag;
    return entry;
}

- (NSMenu *)submenu:(NSString *)title of:(NSMenu *)parent {
    NSMenuItem *entry = [parent addItemWithTitle:title action:nil keyEquivalent:@""];
    entry.submenu = [[NSMenu alloc] initWithTitle:title];
    entry.submenu.autoenablesItems = NO;
    return entry.submenu;
}

- (void)makeMenus {
    menu = [NSMenu new];
    menu.autoenablesItems = NO;
    menu.delegate = self;

    NSMenu *show = [self submenu:@"Show" of:menu];
    for (int i = 0; i < Items; i++) {
        if (i == LabelCount) [show addItem:NSMenuItem.separatorItem];
        // A check box instead of a plain item, so the menu stays open and several items can be changed at once.
        NSButton *box = [NSButton checkboxWithTitle:ItemTitles[i] target:self action:@selector(toggleShown:)];
        box.tag = i;
        box.state = shown.on[i];
        [box sizeToFit];
        NSView *line = [[NSView alloc] initWithFrame:NSMakeRect(0, 0, 200, 24)];
        box.frame = NSMakeRect(14, 3, 180, 18);
        [line addSubview:box];
        NSMenuItem *entry = [[NSMenuItem alloc] initWithTitle:ItemTitles[i] action:nil keyEquivalent:@""];
        entry.view = line;
        [show addItem:entry];
    }

    NSMenu *colors = [self submenu:@"Label colors" of:menu];
    for (int i = 0; i < LabelCount; i++) {
        NSMenu *sub = [self submenu:Labels[i] of:colors];
        sub.delegate = self;
        for (int c = 0; c < ColorCount; c++) {
            NSMenuItem *entry = [self add:ColorNames[c] to:sub action:@selector(setColor:) tag:i * 100 + c];
            entry.image = [NSImage imageWithSize:NSMakeSize(14, 14) flipped:NO drawingHandler:^BOOL(NSRect rect) {
                NSBezierPath *path = [NSBezierPath bezierPathWithRoundedRect:NSInsetRect(rect, 1.5, 1.5) xRadius:3 yRadius:3];
                [Shade(ColorValues[c], NO) setFill];
                [path fill];
                [[NSColor.labelColor colorWithAlphaComponent:0.3] setStroke];
                [path stroke];
                return YES;
            }];
        }
    }

    NSMenu *limits = [self submenu:@"Temperature limits" of:menu];
    for (int i = 0; i < 4; i++) {
        NSMenu *sub = [self submenu:LimitNames[i] of:limits];
        sub.delegate = self;
        for (int degrees = 50; degrees <= 100; degrees += 5) [self add:[NSString stringWithFormat:@"%d°C", degrees] to:sub action:@selector(setLimit:) tag:i * 1000 + degrees];
    }

    alertItem = [self add:@"Overheating alert" to:menu action:@selector(toggleAlert) tag:0];
    alertItem.toolTip = @"Notifies when a temperature stays in the red for 30 seconds";
    [self add:@"Reset highest temperatures" to:menu action:@selector(resetPeaks) tag:0];
    [menu addItem:NSMenuItem.separatorItem];
    loginItem = [self add:@"Start at login" to:menu action:@selector(toggleLogin) tag:0];
    [self add:@"Copy diagnostics" to:menu action:@selector(copyDiagnostics) tag:0].toolTip = @"Copies all readings and sensor names to the clipboard";
    [menu addItem:NSMenuItem.separatorItem];
    [self add:@"Exit" to:menu action:@selector(quit) tag:0];

    shotMenu = [NSMenu new];
    [self add:@"Full screen" to:shotMenu action:@selector(shootScreen) tag:0];
    [self add:@"Last active window" to:shotMenu action:@selector(shootWindow) tag:0];
    [self add:@"Select area" to:shotMenu action:@selector(shootArea) tag:0];
}

- (void)menuNeedsUpdate:(NSMenu *)opened {
    if (opened == menu) {
        alertItem.state = alertsOn;
        loginItem.state = SMAppService.mainAppService.status == SMAppServiceStatusEnabled;
        return;
    }
    for (NSMenuItem *entry in opened.itemArray) {
        if (entry.action == @selector(setColor:)) entry.state = look.colors[entry.tag / 100] == entry.tag % 100;
        if (entry.action == @selector(setLimit:)) {
            int limit = (int)entry.tag / 1000, value = entry.tag % 1000;
            entry.state = look.limits[limit] == value;
            entry.enabled = limit % 2 == 0 ? value < look.limits[limit + 1] : value > look.limits[limit - 1]; // orange stays below red
        }
    }
}

- (void)toggleShown:(NSButton *)box {
    int i = (int)box.tag;
    // Something has to stay visible, otherwise there is nothing left to right-click.
    if (i < LabelCount && shown.on[i] && LabelsOn(shown) == 1) { box.state = NSControlStateValueOn; return; }
    shown.on[i] = !shown.on[i];
    box.state = shown.on[i];
    [NSUserDefaults.standardUserDefaults setBool:shown.on[i] forKey:[@"Show" stringByAppendingString:ItemKeys[i]]];
    [self render];
}

- (void)setColor:(NSMenuItem *)entry {
    int label = (int)entry.tag / 100;
    look.colors[label] = entry.tag % 100;
    [NSUserDefaults.standardUserDefaults setObject:ColorNames[look.colors[label]] forKey:[Labels[label] stringByAppendingString:@"Color"]];
    [self render];
}

- (void)setLimit:(NSMenuItem *)entry {
    int limit = (int)entry.tag / 1000;
    look.limits[limit] = entry.tag % 1000;
    [NSUserDefaults.standardUserDefaults setInteger:look.limits[limit] forKey:LimitKeys[limit]];
    [self render];
}

- (void)toggleAlert {
    alertsOn = !alertsOn;
    [NSUserDefaults.standardUserDefaults setBool:alertsOn forKey:@"Alert"];
    if (alertsOn) [self askForNotifications];
}

- (void)toggleLogin {
    SMAppService *service = SMAppService.mainAppService;
    NSError *error = nil;
    if (service.status == SMAppServiceStatusEnabled) [service unregisterAndReturnError:&error];
    else if (![service registerAndReturnError:&error] || service.status == SMAppServiceStatusRequiresApproval) [SMAppService openSystemSettingsLoginItems]; // turned off by the user in System Settings
}

- (void)resetPeaks {
    dispatch_async(queue, ^{
        [self->sensors resetPeaks];
        dispatch_async(dispatch_get_main_queue(), ^{ [self render]; });
    });
}

- (void)copyDiagnostics {
    CGFloat room = self.room;
    NSString *place = [NSString stringWithFormat:@"Menu bar: room %.0f, width %.0f, height %.0f, extra hidden %d%@", room, layout.width, NSStatusBar.systemStatusBar.thickness, squeeze, hidden];
    dispatch_async(queue, ^{
        NSString *report = [self->sensors.report stringByAppendingFormat:@"\n%@\n", place];
        dispatch_async(dispatch_get_main_queue(), ^{
            [NSPasteboard.generalPasteboard clearContents];
            [NSPasteboard.generalPasteboard setString:report forType:NSPasteboardTypeString];
        });
    });
}

- (void)quit { [NSApp terminate:nil]; }

#pragma mark Notifications

- (void)askForNotifications {
    [UNUserNotificationCenter.currentNotificationCenter requestAuthorizationWithOptions:UNAuthorizationOptionAlert | UNAuthorizationOptionSound completionHandler:^(BOOL granted, NSError *error) {}];
}

- (void)notify:(NSString *)title text:(NSString *)text {
    UNMutableNotificationContent *content = [UNMutableNotificationContent new];
    content.title = title;
    content.body = text;
    [UNUserNotificationCenter.currentNotificationCenter addNotificationRequest:[UNNotificationRequest requestWithIdentifier:title content:content trigger:nil] withCompletionHandler:nil];
}

- (void)userNotificationCenter:(UNUserNotificationCenter *)center willPresentNotification:(UNNotification *)notification withCompletionHandler:(void (^)(UNNotificationPresentationOptions))done {
    done(UNNotificationPresentationOptionBanner | UNNotificationPresentationOptionList);
}

- (void)alertCpu:(BOOL)cpu gpu:(BOOL)gpu {
    NSMutableArray *parts = [NSMutableArray new];
    if (cpu) [parts addObject:[NSString stringWithFormat:@"CPU %@ (limit %d°C)", sensors.cpuTemp, look.limits[1]]];
    if (gpu) [parts addObject:[NSString stringWithFormat:@"GPU %@ (limit %d°C)", sensors.gpuTemp, look.limits[3]]];
    [self notify:@"Overheating for 30 seconds" text:[parts componentsJoinedByString:@"  "]];
    [[NSSound soundNamed:@"Sosumi"] play]; // also heard when Focus hides the notification
}

#pragma mark Screenshots, taken with the screencapture tool of macOS

- (void)shootScreen {
    NSScreen *screen = item.button.window.screen ?: NSScreen.mainScreen;
    for (NSScreen *s in NSScreen.screens) if (NSMouseInRect(NSEvent.mouseLocation, s.frame, NO)) screen = s; // the display the user clicked on
    NSRect r = screen.frame;
    CGFloat top = NSMaxY(NSScreen.screens.firstObject.frame) - NSMaxY(r);
    [self shoot:@[[NSString stringWithFormat:@"-R%.0f,%.0f,%.0f,%.0f", r.origin.x, top, r.size.width, r.size.height]]];
}

- (void)shootWindow {
    NSArray *windows = CFBridgingRelease(CGWindowListCopyWindowInfo(kCGWindowListOptionOnScreenOnly | kCGWindowListExcludeDesktopElements, kCGNullWindowID));
    for (NSDictionary *info in windows) { // from front to back
        CGRect r;
        if ([info[(id)kCGWindowOwnerPID] intValue] != lastApp.processIdentifier || [info[(id)kCGWindowLayer] intValue] != 0 || [info[(id)kCGWindowAlpha] doubleValue] == 0) continue;
        if (!CGRectMakeWithDictionaryRepresentation((CFDictionaryRef)info[(id)kCGWindowBounds], &r) || r.size.width < 40 || r.size.height < 40) continue;
        [self shoot:@[@"-o", [NSString stringWithFormat:@"-l%@", info[(id)kCGWindowNumber]]]];
        return;
    }
    [self notify:@"Screenshot failed" text:@"There is no active window to capture."];
}

- (void)shootArea { [self shoot:@[@"-i", @"-s"]]; }

- (void)shoot:(NSArray *)arguments {
    if (!CGPreflightScreenCaptureAccess()) { CGRequestScreenCaptureAccess(); return; } // macOS asks the user; without it the picture shows only the desktop
    NSDateFormatter *f = [NSDateFormatter new];
    f.locale = [NSLocale localeWithLocaleIdentifier:@"en_US_POSIX"];
    f.dateFormat = @"yyyy-MM-dd HH.mm.ss";
    NSURL *folder = [NSFileManager.defaultManager URLsForDirectory:NSDownloadsDirectory inDomains:NSUserDomainMask].firstObject;
    NSString *name = [folder.path stringByAppendingPathComponent:[@"Screenshot " stringByAppendingString:[f stringFromDate:NSDate.date]]], *path = [name stringByAppendingString:@".png"];
    for (int i = 2; [NSFileManager.defaultManager fileExistsAtPath:path]; i++) path = [name stringByAppendingFormat:@" (%d).png", i];

    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, 300 * NSEC_PER_MSEC), dispatch_get_main_queue(), ^{ // let the menu disappear first
        NSTask *task = [NSTask new];
        task.executableURL = [NSURL fileURLWithPath:@"/usr/sbin/screencapture"];
        task.arguments = [@[@"-x", @"-tpng"] arrayByAddingObjectsFromArray:[arguments arrayByAddingObject:path]];
        BOOL picking = [arguments containsObject:@"-i"];
        task.terminationHandler = ^(NSTask *done) {
            dispatch_async(dispatch_get_main_queue(), ^{ [self finishShot:path cancelled:picking]; });
        };
        NSError *error = nil;
        if (![task launchAndReturnError:&error]) [self notify:@"Screenshot failed" text:error.localizedDescription];
    });
}

- (void)finishShot:(NSString *)path cancelled:(BOOL)mayBeCancelled {
    NSData *png = [NSData dataWithContentsOfFile:path];
    if (!png) {
        if (!mayBeCancelled) [self notify:@"Screenshot failed" text:@"The picture could not be saved in Downloads."];
        return; // Esc in the selection
    }
    [NSPasteboard.generalPasteboard clearContents];
    [NSPasteboard.generalPasteboard setData:png forType:NSPasteboardTypePNG];
    shotTime = NSDate.date;
    [self render];
}
@end

#pragma mark - Start

static BOOL SelfCheck(void) {
    NSString *(^local)(NSString *, double) = ^(NSString *format, double value) { return [NSString localizedStringWithFormat:format, value]; };
    if (![[Sensors shortName:@"Apple M3 Pro"] isEqual:@"M3 Pro"]) return NO;
    if (![[Sensors formatRate:1023 * 1024] isEqual:@"1023 KB/s"] || ![[Sensors formatRate:1.5 * 1024 * 1024] isEqual:local(@"%.1f MB/s", 1.5)]) return NO;
    if (![[Sensors formatDisk:1.21e12 of:2.0003e12] isEqual:local(@"%.2f / 2 TB", 1.21)] || ![[Sensors formatDisk:3e11 of:4.944e11] isEqual:@"300 / 494 GB"]) return NO;
    if ([Sensors joules:2500 unit:@"mJ"] != 2.5 || [Sensors joules:2500000000 unit:@"nJ"] != 2.5 || [Sensors joules:1 unit:@"?"] != -1) return NO;
    if (![[Sensors formatWatts:0.34] isEqual:local(@"%.1f W", 0.3)] || ![[Sensors formatWatts:12.4] isEqual:@"12 W"]) return NO;
    if (Level(60, 60, 80) != 0 || Level(61, 60, 80) != 1 || Level(80, 60, 80) != 1 || Level(81, 60, 80) != 2) return NO;
    Visible all, onlyNet = { .on = { [Net] = YES } };
    for (int i = 0; i < Items; i++) all.on[i] = YES;
    int steps = 0;
    while (HideNext(&all)) steps++;
    if (steps != HideSteps || !all.on[Cpu] || !all.on[Gpu] || HideNext(&onlyNet) || !onlyNet.on[Net]) return NO;
    return [OverheatWatch selfCheck];
}

int main(int argc, const char *argv[]) {
    @autoreleasepool {
        // SimpleHardwareBar --dump: self-check, then one reading
        if (argc == 2 && !strcmp(argv[1], "--dump")) {
            if (!SelfCheck()) { puts("Self-check failed"); return 1; }
            Sensors *s = [Sensors new];
            [s read];
            sleep(1);
            [s read];
            puts(s.report.UTF8String);
            return 0;
        }
        for (NSRunningApplication *other in [NSRunningApplication runningApplicationsWithBundleIdentifier:NSBundle.mainBundle.bundleIdentifier ?: @"-"])
            if (other.processIdentifier != getpid()) return 0;
        static Bar *bar; // NSApplication does not keep its delegate alive
        bar = [Bar new];
        NSApplication.sharedApplication.delegate = bar;
        [NSApp setActivationPolicy:NSApplicationActivationPolicyAccessory];
        [NSApp run];
    }
    return 0;
}
