import 'dart:async';
import 'dart:io';
import 'dart:ui' as ui;

import 'package:flutter/material.dart';
import 'package:flutter/rendering.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:purplemagic/doctor_panel.dart';
import 'package:purplemagic/main.dart';

class DoctorCore extends CoreClient {
  final calls = <Map<String, dynamic>>[];
  Map<String, dynamic> report = {
    'scanId': 'a' * 32,
    'running': false,
    'summary': '本机体检摘要',
    'cards': [
      {
        'id': 'green',
        'title': '通过检查',
        'status': 'passed',
        'message': '文件存在',
        'actions': <String>[],
      },
      {
        'id': 'yellow',
        'title': '需要留意',
        'status': 'warning',
        'message': '请复核代理设置',
        'actions': <String>[],
      },
      {
        'id': 'skip',
        'title': '无法读取',
        'status': 'skipped',
        'message': '系统服务不可用，已跳过',
        'actions': <String>[],
      },
      {
        'id': 'red',
        'title': '需要处理',
        'status': 'error',
        'message': '目标游戏仍在运行',
        'actions': ['close_processes'],
      },
    ],
    'repairs': <Object>[],
  };
  Completer<Map<String, dynamic>>? waiting;
  int stage = 0;
  @override
  Future<Map<String, dynamic>> call(
    String method, [
    Map<String, dynamic>? args,
  ]) async {
    calls.add({'method': method, ...?args});
    if (method == 'doctorFix') {
      stage++;
      if (waiting != null) return waiting!.future;
      return {
        'doctorFix': {
          'succeeded': stage == 3,
          'message': stage == 1
              ? 'DNF.exe · PID 42 · 创建于 2026-12-04T09:00:00Z'
              : stage == 2
              ? 'PID 42 正常关闭超时，请再次确认强制结束'
              : '已结束确认的进程',
          'confirmationId': stage == 1
              ? 'exact-targets'
              : stage == 2
              ? 'force-targets'
              : null,
        },
      };
    }
    return {
      'state': {
        'phase': 'ready',
        'canLogin': false,
        'doctor': report,
        'preferences': {
          'autoCheck': false,
          'diagnostics': {'enabled': true},
        },
        'news': <Object>[],
      },
    };
  }

  @override
  void dispose() {}
}

void main() {
  TestWidgetsFlutterBinding.ensureInitialized();
  final capture = GlobalKey();
  setUpAll(() async {
    final fonts = FontLoader('Microsoft YaHei UI');
    fonts.addFont(
      File('C:/Windows/Fonts/msyh.ttc')
          .readAsBytes()
          .then(ByteData.sublistView),
    );
    await fonts.load();
    final icons = FontLoader('MaterialIcons');
    icons.addFont(rootBundle.load('fonts/MaterialIcons-Regular.otf'));
    await icons.load();
  });
  Future<LauncherController> start(WidgetTester tester, DoctorCore core) async {
    tester.view.physicalSize = const Size(1000, 620);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    final model = LauncherController(client: core)
      ..connected = true
      ..doctor = core.report;
    addTearDown(model.dispose);
    await tester.pumpWidget(
      RepaintBoundary(
        key: capture,
        child: MaterialApp(
          debugShowCheckedModeBanner: false,
          theme: ThemeData.dark().copyWith(
            textTheme: ThemeData.dark().textTheme.apply(
              fontFamily: 'Microsoft YaHei UI',
            ),
          ),
          home: Scaffold(
            body: Center(
              child: SizedBox(width: 720, child: DoctorPanel(model: model)),
            ),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    return model;
  }

  testWidgets('Doctor info is an explanation after skipped and outside passed', (
    tester,
  ) async {
    final core = DoctorCore();
    final info = <String, dynamic>{
      'id': '01_path',
      'title': '运行与客户端路径',
      'status': 'info',
      'message': '当前已是最新版登录器，可直接正常游玩。外层启动文件仍为旧版单文件入口；如需将设置与缓存整理到客户端目录，可按需从官网下载新版 PurpleMagic.exe 替换外层文件（非必须）。',
      'actions': <String>[],
    };
    final original = core.report['cards'] as List;
    core.report['cards'] = [info];
    final model = await start(tester, core);
    final infoCard = find.byKey(const Key('doctor-card-01_path'));
    expect(find.text('说明'), findsOneWidget);
    expect(find.text('无法检查 · 跳过'), findsNothing);
    expect(find.descendant(of: infoCard, matching: find.byIcon(Icons.info_outline)), findsOneWidget);
    expect(tester.widget<Text>(find.text('说明')).style?.color, const Color(0xff9fc5e8));
    core.report['cards'] = [original[0], info, original[2]];
    model.notifyListeners();
    await tester.pumpAndSettle();
    expect(tester.getTopLeft(find.byKey(const Key('doctor-card-skip'))).dy,
        lessThan(tester.getTopLeft(infoCard).dy));
    expect(find.byKey(const Key('doctor-card-green')), findsNothing);
    expect(find.descendant(of: find.byKey(const Key('doctor-passed')), matching: infoCard), findsNothing);
    expect(find.descendant(of: infoCard, matching: find.text('无法检查 · 跳过')), findsNothing);
    await tester.runAsync(() async {
      final boundary = capture.currentContext!.findRenderObject()! as RenderRepaintBoundary;
      final shot = await boundary.toImage(pixelRatio: 1);
      final bytes = await shot.toByteData(format: ui.ImageByteFormat.png);
      final file = File('artifacts/screenshots/doctor-info.png');
      await file.parent.create(recursive: true);
      await file.writeAsBytes(bytes!.buffer.asUint8List());
      shot.dispose();
    });
    await tester.ensureVisible(find.byKey(const Key('doctor-passed')));
    await tester.tap(find.byKey(const Key('doctor-passed')));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('doctor-card-green')), findsOneWidget);
    expect(find.descendant(of: find.byKey(const Key('doctor-passed')), matching: infoCard), findsNothing);
    expect(tester.takeException(), isNull);
  });

  testWidgets('Doctor normal files security firewall and disabled UDP stay calm', (tester) async {
    final core = DoctorCore();
    core.report['cards'] = [
      for (final entry in {'02_files': 'passed', '03_security': 'info', '04_firewall': 'passed', '11_udp': 'info'}.entries)
        {'id': entry.key, 'title': entry.key, 'status': entry.value, 'message': '正常检查结果', 'actions': <String>[]},
    ];
    await start(tester, core);
    expect(find.text('说明'), findsNWidgets(2));
    for (final text in tester.widgetList<Text>(find.text('说明'))) {
      expect(text.style?.color, const Color(0xff9fc5e8));
    }
    expect(find.text('需要处理'), findsNothing);
    expect(find.text('需要留意'), findsNothing);
    expect(find.text('无法检查 · 跳过'), findsNothing);
    expect(find.text('已通过 2 项'), findsOneWidget);
    expect(find.byKey(const Key('doctor-card-02_files')), findsNothing);
    expect(find.byKey(const Key('doctor-card-04_firewall')), findsNothing);
    for (final id in ['03_security', '11_udp']) {
      final card = find.byKey(Key('doctor-card-$id'));
      expect(card, findsOneWidget);
      expect(find.descendant(of: card, matching: find.byIcon(Icons.info_outline)), findsOneWidget);
      expect(find.descendant(of: find.byKey(const Key('doctor-passed')), matching: card), findsNothing);
    }
    await tester.ensureVisible(find.byKey(const Key('doctor-passed')));
    await tester.tap(find.byKey(const Key('doctor-passed')));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('doctor-card-02_files')), findsOneWidget);
    expect(find.byKey(const Key('doctor-card-04_firewall')), findsOneWidget);
    expect(tester.takeException(), isNull);
  });

  testWidgets('Doctor orders error warning skipped and folds passed checks', (
    tester,
  ) async {
    await start(tester, DoctorCore());
    expect(
      tester.getTopLeft(find.byKey(const Key('doctor-card-red'))).dy,
      lessThan(
        tester.getTopLeft(find.byKey(const Key('doctor-card-yellow'))).dy,
      ),
    );
    expect(
      tester.getTopLeft(find.byKey(const Key('doctor-card-yellow'))).dy,
      lessThan(tester.getTopLeft(find.byKey(const Key('doctor-card-skip'))).dy),
    );
    expect(find.byKey(const Key('doctor-card-green')), findsNothing);
    await tester.runAsync(() async {
      final boundary =
          capture.currentContext!.findRenderObject()! as RenderRepaintBoundary;
      final shot = await boundary.toImage(pixelRatio: 1);
      final bytes = await shot.toByteData(format: ui.ImageByteFormat.png);
      final file = File('artifacts/screenshots/doctor-center.png');
      await file.parent.create(recursive: true);
      await file.writeAsBytes(bytes!.buffer.asUint8List());
      shot.dispose();
    });
    await tester.ensureVisible(find.byKey(const Key('doctor-passed')));
    await tester.tap(find.byKey(const Key('doctor-passed')));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('doctor-card-green')), findsOneWidget);
    expect(tester.takeException(), isNull);
  });
  testWidgets(
    'Doctor exact process preview and separate force confirmation tokens',
    (tester) async {
      final core = DoctorCore();
      await start(tester, core);
      await tester.tap(
        find.byKey(const Key('doctor-action-close_processes-red')),
      );
      await tester.pumpAndSettle();
      expect(find.textContaining('创建于 2026'), findsOneWidget);
      expect(core.calls.last['confirmed'], false);
      await tester.tap(find.byKey(const Key('doctor-confirm')));
      await tester.pumpAndSettle();
      expect(core.calls.last['confirmationId'], 'exact-targets');
      expect(find.text('再次确认：强制结束？'), findsOneWidget);
      await tester.tap(find.byKey(const Key('doctor-confirm')));
      await tester.pumpAndSettle();
      expect(core.calls.last['confirmationId'], 'force-targets');
      expect(find.textContaining('已结束确认的进程'), findsOneWidget);
    },
  );
  testWidgets(
    'Doctor cancellation performs no confirmed mutation and busy blocks repeats',
    (tester) async {
      final core = DoctorCore();
      await start(tester, core);
      await tester.tap(
        find.byKey(const Key('doctor-action-close_processes-red')),
      );
      await tester.pumpAndSettle();
      await tester.tap(find.text('取消'));
      await tester.pumpAndSettle();
      expect(core.calls.where((c) => c['confirmed'] == true), isEmpty);
      core.waiting = Completer();
      await tester.tap(
        find.byKey(const Key('doctor-action-close_processes-red')),
      );
      await tester.pump();
      expect(
        tester
            .widget<TextButton>(
              find.byKey(const Key('doctor-action-close_processes-red')),
            )
            .onPressed,
        isNull,
      );
      core.waiting!.complete({
        'doctorFix': {'succeeded': false, 'message': '拒绝：进程身份已变化'},
      });
      await tester.pumpAndSettle();
      expect(find.textContaining('拒绝：进程身份已变化'), findsOneWidget);
    },
  );
  testWidgets('Doctor export cancellation and fixed Security URI channel', (
    tester,
  ) async {
    final core = DoctorCore();
    core.report['cards'] = [
      {
        'id': 'security',
        'title': '安全软件',
        'status': 'warning',
        'message': '查看隔离',
        'actions': ['open_security'],
      },
    ];
    final methods = <MethodCall>[];
    const channel = MethodChannel('dnf90.preview/window');
    TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
        .setMockMethodCallHandler(channel, (call) async {
          methods.add(call);
          return null;
        });
    addTearDown(
      () => TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger
          .setMockMethodCallHandler(channel, null),
    );
    await start(tester, core);
    await tester.tap(find.byKey(const Key('doctor-export')));
    await tester.pumpAndSettle();
    expect(
      core.calls.where((c) => c['method'] == 'doctorExportBundle'),
      isEmpty,
    );
    await tester.tap(
      find.byKey(const Key('doctor-action-open_security-security')),
    );
    await tester.pumpAndSettle();
    expect(methods.last.method, 'openWindowsSecurity');
    expect(methods.last.arguments, isNull);
  });
  testWidgets('Deep capture is off by default and consent is explicit', (
    tester,
  ) async {
    final core = DoctorCore();
    final model = await start(tester, core);
    await tester.ensureVisible(find.byKey(const Key('doctor-advanced')));
    await tester.tap(find.byKey(const Key('doctor-advanced')));
    await tester.pumpAndSettle();
    await tester.ensureVisible(find.byKey(const Key('doctor-deep-capture')));
    expect(
      tester
          .widget<SwitchListTile>(find.byKey(const Key('doctor-deep-capture')))
          .value,
      false,
    );
    await tester.tap(find.byKey(const Key('doctor-deep-capture')));
    await tester.pumpAndSettle();
    expect(core.calls.where((c) => c['method'] == 'preferences'), isEmpty);
    await tester.tap(find.text('取消'));
    await tester.pumpAndSettle();
    expect(model.attachCrashDebugger, false);
    await tester.tap(find.byKey(const Key('doctor-deep-capture')));
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('doctor-confirm')));
    await tester.pumpAndSettle();
    final saved = core.calls.lastWhere((c) => c['method'] == 'preferences');
    expect(saved['diagnostics']['attachCrashDebugger'], true);
    expect(saved['diagnostics']['consentVersion'], 3);
  });
  testWidgets('Permanent and error banner entries open Doctor', (tester) async {
    tester.view.physicalSize = const Size(1000, 620);
    tester.view.devicePixelRatio = 1;
    addTearDown(tester.view.resetPhysicalSize);
    addTearDown(tester.view.resetDevicePixelRatio);
    final core = DoctorCore();
    final model = LauncherController(client: core);
    addTearDown(model.dispose);
    await tester.pumpWidget(LauncherPreview(controller: model));
    await tester.pumpAndSettle();
    expect(find.byKey(const Key('launcher-doctor-entry')), findsOneWidget);
    core.onState?.call({
      'phase': 'error',
      'message': '连接检测 C02：频道握手失败',
      'doctor': core.report,
      'preferences': <String, dynamic>{},
      'news': <Object>[],
    });
    await tester.pumpAndSettle();
    await tester.tap(find.byKey(const Key('doctor-error-banner')));
    await tester.pumpAndSettle();
    expect(find.byType(DoctorPanel), findsOneWidget);
    expect(
      core.calls.lastWhere(
        (c) => c['method'] == 'doctorRun',
      )['lastFailureCode'],
      'C02',
    );
  });
}
