import awauiBridge from 'libawaui_ohos_bridge.so';

@Entry
@Component
struct OctopusAwAUIPage {
  onBackPress(): boolean {
    return awauiBridge.backPressed();
  }

  build() {
    Column() {
      XComponent({
        id: 'awaui_surface',
        type: XComponentType.SURFACE,
        libraryname: 'awaui_ohos_bridge'
      })
        .width('100%')
        .height('100%')
    }
    .width('100%')
    .height('100%')
  }
}
