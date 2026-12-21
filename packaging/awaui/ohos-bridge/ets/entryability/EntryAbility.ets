import { AbilityConstant, Configuration, UIAbility, Want } from '@kit.AbilityKit';
import { window } from '@kit.ArkUI';
import { hilog } from '@kit.PerformanceAnalysisKit';
import awauiBridge from 'libawaui_ohos_bridge.so';

const LOG_DOMAIN = 0x0204;
const LOG_TAG = 'OctopusAwAUI';

export default class EntryAbility extends UIAbility {
  private pendingUri: string | undefined = undefined;
  private initialized: boolean = false;

  onCreate(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    this.captureIncomingUri(want);
  }

  onNewWant(want: Want, _launchParam: AbilityConstant.LaunchParam): void {
    this.captureIncomingUri(want);
    if (this.initialized) {
      this.flushPendingUri();
    }
  }

  onWindowStageCreate(windowStage: window.WindowStage): void {
    try {
      const mainWindow = windowStage.getMainWindowSync();
      const props = mainWindow.getWindowProperties();
      const rect = props.windowRect;
      awauiBridge.init(rect.width > 0 ? rect.width : 1080, rect.height > 0 ? rect.height : 2340, 3.0);
      this.initialized = true;

      windowStage.loadContent('pages/Index', (error) => {
        if (error.code) {
          hilog.error(LOG_DOMAIN, LOG_TAG, 'loadContent failed: %{public}d', error.code);
        }
      });
      this.flushPendingUri();
    } catch (error) {
      hilog.error(LOG_DOMAIN, LOG_TAG, 'onWindowStageCreate error: %{public}s', (error as Error).message);
    }
  }

  onWindowStageWillDestroy(_windowStage: window.WindowStage): void {
    this.initialized = false;
    awauiBridge.shutdown();
  }

  onForeground(): void {
    if (this.initialized) {
      awauiBridge.setLifecycle(1);
    }
  }

  onBackground(): void {
    if (this.initialized) {
      awauiBridge.setLifecycle(2);
    }
  }

  onConfigurationUpdate(_config: Configuration): void {
    // Theme and orientation updates are driven by AwAUI.HarmonyOS native callbacks.
  }

  private captureIncomingUri(want: Want): void {
    if (want.uri !== undefined && want.uri.length > 0) {
      this.pendingUri = want.uri;
    }
  }

  private flushPendingUri(): void {
    if (this.pendingUri !== undefined && this.pendingUri.length > 0) {
      const uri = this.pendingUri;
      this.pendingUri = undefined;
      awauiBridge.openUri(uri);
    }
  }
}
