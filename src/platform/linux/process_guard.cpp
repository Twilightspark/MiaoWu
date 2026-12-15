#include <cerrno>
#include <csignal>
#include <cstdlib>
#include <sys/prctl.h>
#include <sys/wait.h>
#include <unistd.h>

namespace {
volatile sig_atomic_t group = 0;

void terminateTree(int)
{
    if (group > 0)
        kill(-group, SIGKILL);
}

void closeControlCopies()
{
    // 只有实际插件持有控制管道。监管助手不会延迟控制 EOF。
    close(STDIN_FILENO);
    close(STDOUT_FILENO);
    close(STDERR_FILENO);
}
} // namespace

int main(int argc, char **argv)
{
    if (argc < 3)
        return 125;

    sigset_t blocked, oldMask;
    sigemptyset(&blocked);
    sigaddset(&blocked, SIGTERM);
    if (sigprocmask(SIG_BLOCK, &blocked, &oldMask) != 0)
        return 125;

    struct sigaction action{};
    action.sa_handler = terminateTree;
    sigemptyset(&action.sa_mask);
    if (sigaction(SIGTERM, &action, nullptr) != 0 ||
        prctl(PR_SET_PDEATHSIG, SIGTERM) != 0 ||
        getppid() != std::strtol(argv[1], nullptr, 10))
        return 125;

    const pid_t child = fork();
    if (child < 0)
        return 125;
    if (child == 0) {
        if (setpgid(0, 0) != 0)
            _exit(125);
        struct sigaction defaults{};
        defaults.sa_handler = SIG_DFL;
        sigemptyset(&defaults.sa_mask);
        if (sigaction(SIGTERM, &defaults, nullptr) != 0 ||
            sigprocmask(SIG_UNBLOCK, &blocked, nullptr) != 0)
            _exit(125);
        execv(argv[2], argv + 2);
        _exit(126);
    }

    group = child;
    // 父子均尝试建立组，避免 exec 与父进程死亡的竞态。
    if (setpgid(child, child) != 0 && errno != EACCES && errno != ESRCH) {
        kill(child, SIGKILL);
        return 125;
    }
    closeControlCopies();
    if (sigprocmask(SIG_UNBLOCK, &blocked, nullptr) != 0) {
        terminateTree(0);
        return 125;
    }

    // 先观察退出而不回收组首 PID，再终止余下成员，避免 PID 复用。
    siginfo_t info{};
    int result;
    do {
        result = waitid(P_PID, id_t(child), &info, WEXITED | WNOWAIT);
    } while (result != 0 && errno == EINTR);
    terminateTree(0);
    group = 0;
    int status = 0;
    if (result != 0)
        return 125;
    while (waitpid(child, &status, 0) < 0) {
        if (errno != EINTR)
            return 125;
    }
    return WIFEXITED(status) ? WEXITSTATUS(status) : 128 + WTERMSIG(status);
}
