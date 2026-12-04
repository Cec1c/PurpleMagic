import 'dart:convert';

import 'package:flutter_test/flutter_test.dart';
import 'package:purplemagic/launcher_controller.dart';

void main() {
  const reason = '登录器所在目录路径过长，请移动到较短目录后重新打开。';
  test('safe Host first line survives split UTF8 and waits for EOF', () async {
    final bytes = utf8.encode(
      '$startupErrorPrefix$reason\r\nC:\\private token=secret',
    );
    final chunks = Stream.fromIterable(bytes.map((byte) => [byte]));
    expect(await captureStartupFailure(chunks), reason);
  });
  test('unknown diagnostics and later safe lines are never exposed', () async {
    for (final raw in [
      'Unhandled Exception C:\\private token=secret\n$startupErrorPrefix$reason',
      '${startupErrorPrefix}C:\\private\\secret',
      '$startupErrorPrefix$reason token=secret',
      '${'x' * 100000}\n$startupErrorPrefix$reason',
      '',
    ]) {
      expect(await captureStartupFailure(Stream.value(utf8.encode(raw))), '');
    }
  });
  test(
    'control characters are removed and malformed UTF8 fails closed',
    () async {
      expect(
        await captureStartupFailure(
          Stream.value(utf8.encode('$startupErrorPrefix\x1b$reason')),
        ),
        reason,
      );
      expect(await captureStartupFailure(Stream.value([0xff, 0xfe])), '');
    },
  );
}
