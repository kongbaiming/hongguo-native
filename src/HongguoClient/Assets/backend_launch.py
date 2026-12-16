# -*- coding: utf-8 -*-
"""后端启动包装: 补上 phone-account-protocol 搜索路径后运行 desktop_bootstrap。

为什么需要它:
    后端 bootstrap 只在 desktop_public_player.install() 成功时才执行
        sys.path.insert(0, root / 'phone-account-protocol')
    而客户端为了打通搜索会往 base_query 注入已注册设备的 iid/device_id,
    这会让 install() 因"base_query 键数不是 9 个"而静默返回 False。
    于是 phone_account_device 等模块导入失败, 所有依赖 guest 设备上下文的功能
    (追剧加入 / 检查更新) 直接抛 ModuleNotFoundError, 对外表现为 HTTP 503。

    不能用 PYTHONPATH 解决: 后端自带的 python 运行时忽略 PYTHONPATH
    (实测: 设与不设 PYTHONPATH, sys.path 完全一致)。

用法:
    python backend_launch.py <后端目录>
"""
import os
import runpy
import sys


def main():
    if len(sys.argv) != 2:
        raise ValueError('usage: backend_launch.py <backend-dir>')

    backend = os.path.abspath(sys.argv[1])
    sys.path.insert(0, os.path.join(backend, 'phone-account-protocol'))

    # run_name='__main__' 让 bootstrap 的 `if __name__ == "__main__": main()` 生效;
    # run_path 会把 bootstrap 所在目录放进 sys.path, 它的 root 解析不受影响。
    runpy.run_path(os.path.join(backend, 'desktop_bootstrap.py'), run_name='__main__')


if __name__ == '__main__':
    main()
