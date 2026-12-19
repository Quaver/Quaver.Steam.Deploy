#import <Cocoa/Cocoa.h>

@interface QuaverAppDelegate : NSObject <NSApplicationDelegate>
@property(nonatomic) BOOL launchedGame;
@end

@implementation QuaverAppDelegate

- (NSString *)installDirectory {
    NSURL *bundleURL = [[NSBundle mainBundle] bundleURL];
    return [[[bundleURL URLByDeletingLastPathComponent] path] stringByStandardizingPath];
}

- (void)launchQuaverWithArguments:(NSArray<NSString *> *)arguments {
    NSString *installDirectory = [self installDirectory];
    NSString *launcherPath = [installDirectory stringByAppendingPathComponent:@"Quaver"];

    NSTask *task = [[NSTask alloc] init];
    task.executableURL = [NSURL fileURLWithPath:launcherPath];
    task.currentDirectoryURL = [NSURL fileURLWithPath:installDirectory isDirectory:YES];
    task.arguments = arguments ?: @[];

    NSMutableDictionary *environment = [[[NSProcessInfo processInfo] environment] mutableCopy];
    environment[@"QUAVER_INSTALL_DIR"] = installDirectory;
    environment[@"SDL_APP_NAME"] = @"Quaver";
    task.environment = environment;

    NSError *error = nil;
    if (![task launchAndReturnError:&error]) {
        NSLog(@"Failed to launch Quaver: %@", error);
    }

    self.launchedGame = YES;
}

- (void)applicationDidFinishLaunching:(NSNotification *)notification {
    dispatch_after(dispatch_time(DISPATCH_TIME_NOW, (int64_t)(0.2 * NSEC_PER_SEC)), dispatch_get_main_queue(), ^{
        if (!self.launchedGame) {
            [self launchQuaverWithArguments:@[]];
        }

        [NSApp terminate:nil];
    });
}

- (void)application:(NSApplication *)application openURLs:(NSArray<NSURL *> *)urls {
    NSMutableArray<NSString *> *arguments = [NSMutableArray arrayWithCapacity:urls.count];

    for (NSURL *url in urls) {
        [arguments addObject:url.isFileURL ? url.path : url.absoluteString];
    }

    [self launchQuaverWithArguments:arguments];
    [NSApp terminate:nil];
}

- (BOOL)application:(NSApplication *)sender openFile:(NSString *)filename {
    [self launchQuaverWithArguments:@[filename]];
    [NSApp terminate:nil];
    return YES;
}

@end

int main(int argc, const char * argv[]) {
    @autoreleasepool {
        NSApplication *application = [NSApplication sharedApplication];
        QuaverAppDelegate *delegate = [[QuaverAppDelegate alloc] init];
        application.delegate = delegate;
        [application run];
    }

    return 0;
}
