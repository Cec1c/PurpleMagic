import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:purplemagic/main.dart';

import 'preview_test.dart' show FakeCore;

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  setUpAll(() async {
    final font = File(
      '${Platform.environment['WINDIR'] ?? 'C:/Windows'}/Fonts/msyh.ttc',
    );
    final loader = FontLoader('Microsoft YaHei UI');
    loader.addFont(
      font.readAsBytes().then((bytes) => ByteData.sublistView(bytes)),
    );
    await loader.load();
    final icons = FontLoader('MaterialIcons');
    icons.addFont(rootBundle.load('fonts/MaterialIcons-Regular.otf'));
    await icons.load();
  });
  testWidgets(
    'legacy capabilities default to registration and password change',
    (tester) async {
      final model = LauncherController(client: FakeCore());
      addTearDown(model.dispose);
      tester.view.physicalSize = const Size(1440, 810);
      tester.view.devicePixelRatio = 1;
      addTearDown(tester.view.resetPhysicalSize);
      addTearDown(tester.view.resetDevicePixelRatio);
      final capture = GlobalKey();
      await tester.pumpWidget(
        RepaintBoundary(
          key: capture,
          child: LauncherPreview(controller: model),
        ),
      );
      await tester.pumpAndSettle();
      expect(find.text('账号注册'), findsOneWidget);
      expect(find.text('修改密码'), findsOneWidget);
      expect(find.text('90 级  ·  阿拉德冒险'), findsOneWidget);
      expect(model.updatesEnabled, isTrue);
      expect(find.byKey(const Key('check-update')), findsOneWidget);
      await tester.pumpWidget(const SizedBox.shrink());
    },
  );

  testWidgets('local direct hides updates and retains client tools', (
    tester,
  ) async {
    final core = FakeCore();
    core.state.addAll({
      'serverProfile': 's5a9',
      'updatesEnabled': false,
      'registrationEnabled': false,
      'passwordChangeEnabled': false,
      'source': '本机直连',
      'message': '本机直连模式（127.0.0.1:23100），启动服务端后即可登录。',
    });
    final model = LauncherController(client: core);
    addTearDown(model.dispose);
    tester.view.physicalSize = const Size(1440, 810);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    final capture = GlobalKey();
    await tester.pumpWidget(
      RepaintBoundary(
        key: capture,
        child: LauncherPreview(controller: model),
      ),
    );
    await tester.pumpAndSettle();
    expect(model.updatesEnabled, isFalse);
    expect(find.byKey(const Key('check-update')), findsNothing);
    expect(find.text('账号注册'), findsNothing);
    expect(find.text('95 级  ·  阿拉德冒险'), findsOneWidget);
    expect(find.byKey(const Key('primary')), findsOneWidget);
    expect(find.byKey(const Key('directory')), findsOneWidget);
    expect(find.byKey(const Key('launcher-doctor-entry')), findsOneWidget);
    await tester.runAsync(() async {
      final context = tester.element(find.byType(PreviewHome));
      await Future.wait(
        [
          'assets/background.webp',
          'assets/announcement.webp',
          'brand/witch.png',
        ].map((name) => precacheImage(AssetImage(name), context)),
      );
    });
    await tester.pumpAndSettle();
    await tester.runAsync(() async {
      final boundary =
          capture.currentContext!.findRenderObject()! as RenderRepaintBoundary;
      final image = await boundary.toImage();
      final bytes = await image.toByteData(format: ui.ImageByteFormat.png);
      final file = File('artifacts/screenshots/s5a9-local-direct.png');
      await file.parent.create(recursive: true);
      await file.writeAsBytes(bytes!.buffer.asUint8List());
      image.dispose();
    });
    await tester.tap(find.byKey(const Key('settings')));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('auto-update')), findsNothing);
    expect(find.byKey(const Key('settings-check-update')), findsNothing);
    expect(find.byKey(const Key('reset-game-config')), findsOneWidget);
    expect(find.byKey(const Key('diagnostics-settings')), findsOneWidget);
    expect(find.text('本机直连'), findsWidgets);
    expect(tester.takeException(), isNull);
    await tester.pumpWidget(const SizedBox.shrink());
  });

  for (final registration in [false, true]) {
    testWidgets(
      's5a9 optional registration=$registration and no ticket controls',
      (tester) async {
        final core = FakeCore();
        core.state.addAll({
          'serverProfile': 's5a9',
          'registrationEnabled': registration,
          'passwordChangeEnabled': false,
          'qqBindingEnabled': false,
        });
        final model = LauncherController(client: core);
        (core.state['preferences'] as Map<String, dynamic>)['clientDirectory'] =
            r'D:\Games\DNF95';
        addTearDown(model.dispose);
        tester.view.physicalSize = const Size(1440, 810);
        tester.view.devicePixelRatio = 1;
        addTearDown(tester.view.resetPhysicalSize);
        addTearDown(tester.view.resetDevicePixelRatio);
        final capture = GlobalKey();
        await tester.pumpWidget(
          RepaintBoundary(
            key: capture,
            child: LauncherPreview(controller: model),
          ),
        );
        await tester.pumpAndSettle();
        expect(find.text('账号注册'), registration ? findsOneWidget : findsNothing);
        expect(find.text('修改密码'), findsNothing);
        expect(find.text('绑定 QQ'), findsNothing);
        expect(find.text('95 级  ·  阿拉德冒险'), findsOneWidget);
        await tester.runAsync(() async {
          final context = tester.element(find.byType(PreviewHome));
          await Future.wait(
            [
              'assets/background.webp',
              'assets/announcement.webp',
              'brand/witch.png',
            ].map((asset) => precacheImage(AssetImage(asset), context)),
          );
        });
        await tester.pumpAndSettle();
        await tester.runAsync(() async {
          final boundary =
              capture.currentContext!.findRenderObject()!
                  as RenderRepaintBoundary;
          final image = await boundary.toImage();
          final bytes = await image.toByteData(format: ui.ImageByteFormat.png);
          final file = File(
            'artifacts/screenshots/s5a9-registration-$registration.png',
          );
          await file.parent.create(recursive: true);
          await file.writeAsBytes(bytes!.buffer.asUint8List());
          image.dispose();
        });
        if (registration) {
          await tester.tap(find.text('账号注册'));
          await tester.pumpAndSettle();
          expect(find.text('确认密码'), findsOneWidget);
          core.state['registrationEnabled'] = false;
          core.emit();
          await tester.pumpAndSettle();
          expect(find.text('确认密码'), findsNothing);
        }
        expect(tester.takeException(), isNull);
        await tester.pumpWidget(const SizedBox.shrink());
      },
    );
  }
}
