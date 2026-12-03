# MiPlay app icon

用户选择视觉方案1：蓝色播放符号与两道声波。浅色使用珍珠白底，深色使用深蓝灰底；蓝色标志保留相同位置和轮廓。

- `MiPlay-Light.png` / `MiPlay-Dark.png`：内置imagegen制作的全幅原图，1254×1254、不透明，没有预裁圆角、外围留白或展示投影。
- `AppIcon.icon/Assets/Light.png` / `Dark.png`：用`sips`等比缩放至1024×1024的正式全幅图，不改变图形、添加边框或手工遮罩。
- `AppIcon.icon/icon.json`：原生Icon Composer文档，按默认／深色外观选择PNG。关闭图层额外玻璃、阴影与透明度，保留已选素材的形状与渐变。
- `prompts.json`：内置imagegen的原图制作与深色外观编辑提示词。

打包调用`python3 scripts/build-macos-icons.py <Contents/Resources>`，用当前Xcode的`actool`生成`Assets.car`与`AppIcon.icns`，将编译器产出的Info.plist图标键合入应用，再完成最终签名。不要把全幅图直接转换成传统icns并假定旧系统会自动裁切。

现代外轮廓与图标外观由系统管理。图标外观是macOS独立的用户设置，不通过`NSApp.applicationIconImage`强行绑定MiPlay窗口主题；日间／夜间窗口选择仍使用现有外观设置。

本地可用Icon Composer的`ictool`对Default和Dark进行离线预览，或用`assetutil --info Assets.car`核验浅色、深色、系统着色栈和传统多尺寸资源。工具的实际rendition参数为`Default`和`Dark`，不是`light-color`/`dark-color`。
